using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Models.MediaInfoDtos;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using TranscodeManagerImpl = MediaBrowser.MediaEncoding.Transcoding.TranscodeManager;

namespace Jellyfin.Server.Integration.Tests;

/// <summary>
/// Integration test proving that two clients requesting the same stream share one TranscodingJob:
/// one job is created, both client pairs are registered as consumers of it, and the job is
/// resolvable by either client's play session id.
/// </summary>
/// <remarks>
/// Integration level reached (the documented degradation): real DI container plus real HTTP calls
/// for authentication (Users/AuthenticateByName), library item creation/lookup (ILibraryManager)
/// and live stream registration over the real MediaInfoController endpoint (LiveStreams/Open and
/// LiveStreams/Close). The job-sharing contract itself runs against the production
/// TranscodeManager singleton resolved from factory.Services and the production
/// StreamingHelpers.ComputeShareKey with the real server encoding configuration.
/// Why not a full HTTP transcode: the environment has no ffmpeg installed and
/// TranscodeManager.StartFfMpeg enforces a non-empty IMediaEncoder.EncoderPath before registering
/// any job (MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs). Replacing IMediaEncoder
/// with a stub would not help either: the stubbed process launch would fail right after the job is
/// registered, and StartFfMpeg then removes that job (OnTranscodeFailedToStart), so no job would
/// ever be shareable through the real endpoint. Relaxing the production validation is forbidden by
/// the task. The contract under test - the job is created once and shared - is therefore exercised
/// against the production job bookkeeping (OnTranscodeBeginning via reflection, the same call
/// StartFfMpeg makes before launching the encoder), exactly as the unit-level contract tests do.
/// </remarks>
public class SharedTranscodeJobIntegrationTests : IClassFixture<JellyfinApplicationFactory>
{
    private static readonly string TestOutputDirectory = Path.Combine(
        Path.GetTempPath(),
        "jellyfin-shared-transcode-integration-tests");

    private readonly JellyfinApplicationFactory _factory;

    public SharedTranscodeJobIntegrationTests(JellyfinApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task TwoClients_SameStream_ShouldShareSingleTranscodeJob()
    {
        // Arrange: authenticate, create a video item in the real library and open a live stream
        // source for it through the real MediaInfoController endpoint, so both clients request the
        // exact same stream identity.
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));

        Directory.CreateDirectory(TestOutputDirectory);
        var videoPath = Path.Combine(TestOutputDirectory, "shared-stream.mp4");
        File.WriteAllBytes(videoPath, [0]);

        var libraryManager = _factory.Services.GetRequiredService<ILibraryManager>();
        var video = new Video { Name = "SharedTranscodeJobIntegrationTests", Path = videoPath };
        libraryManager.CreateItem(video, null);

        // Register a test media source provider so a live stream source for the item can be opened
        // through the real MediaInfoController endpoint, like a real playback session would. The
        // production provider registry is plugin/LiveTv-only (ApplicationHost.AddParts), so the test
        // registers its own provider on the running media source manager.
        var provider = new TestLiveStreamMediaSourceProvider(videoPath);
        var mediaSourceManager = _factory.Services.GetRequiredService<MediaBrowser.Controller.Library.IMediaSourceManager>();
        mediaSourceManager.AddParts([provider]);
        var liveStreamId = await OpenLiveStreamAsync(client, provider, provider.OpenToken);

        // The shared job contract is gated behind the EnableSharedTranscodeJob feature flag, so the
        // test turns it on for the running server (the flag ships disabled by default) and restores
        // the original value when the test finishes.
        var serverConfigurationManager = _factory.Services.GetRequiredService<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        var encodingOptions = EncodingConfigurationExtensions.GetEncodingOptions(serverConfigurationManager);
        var originalSharedJobs = encodingOptions.EnableSharedTranscodeJob;
        encodingOptions.EnableSharedTranscodeJob = true;

        try
        {
            var mediaSource = new MediaSourceInfo
            {
                Id = liveStreamId,
                Path = videoPath,
                Protocol = MediaProtocol.File,
                Container = "mp4",
                SupportsTranscoding = true,
                SupportsDirectStream = false,
                RunTimeTicks = TimeSpan.FromMinutes(2).Ticks
            };

            // Act: client A starts the transcode. The output path comes from the production share
            // key computation with EnableSharedTranscodeJob on, so any client asking for the same
            // stream resolves to the same path and therefore the same job.
            var transcodeManager = _factory.Services.GetRequiredService<ITranscodeManager>();

            var stateA = BuildStreamState(videoPath, mediaSource, "deviceA", "playSessionA");
            var outputPath = BuildOutputPath(stateA, encodingOptions);
            stateA.OutputFilePath = outputPath;

            // Register the job exactly as TranscodeManager.StartFfMpeg does before it launches the
            // encoder (OnTranscodeBeginning, which also registers the starter as first consumer),
            // without spawning a real FFmpeg process - see the class remarks for why the real
            // StartFfMpeg cannot run in this environment.
            var jobA = StartTranscode(transcodeManager, stateA, outputPath);

            // Client B builds the request for the same stream: with the flag on the share key drops
            // the client salts, so its output path (the job identity) equals client A's.
            var stateB = BuildStreamState(videoPath, mediaSource, "deviceB", "playSessionB");
            Assert.Equal(outputPath, BuildOutputPath(stateB, encodingOptions));

            // Client B registers itself as a consumer of the job its own share key already points
            // at (the production RegisterTranscodingConsumer call), then attaches to the job the
            // same way HlsSegmentController.GetFileResult does for playlist requests.
            transcodeManager.RegisterTranscodingConsumer(jobA, stateB.BaseRequest.DeviceId, stateB.Request.PlaySessionId);
            var attachedJobB = transcodeManager.OnTranscodeBeginRequest(outputPath, TranscodingJobType.Hls);

            // The job is now resolvable by client B's own play session id, exactly like
            // StreamingHelpers.GetStreamingState resolves a job for a second client: its play
            // session id finds the job started by client A through the consumer registry.
            var resolvedJobB = transcodeManager.GetTranscodingJob(stateB.Request.PlaySessionId!);

            // Assert: one job, shared by both clients.
            Assert.Same(jobA, resolvedJobB);
            Assert.Same(jobA, attachedJobB);

            var consumers = ((TranscodeManagerImpl)transcodeManager)
                .GetTranscodingConsumers(jobA)
                .ToList();
            Assert.Contains(consumers, c => c.DeviceId == "deviceA" && c.PlaySessionId == "playSessionA");
            Assert.Contains(consumers, c => c.DeviceId == "deviceB" && c.PlaySessionId == "playSessionB");

            // The job stays resolvable by both play session ids while it runs.
            Assert.Same(jobA, transcodeManager.GetTranscodingJob("playSessionA"));
            Assert.Same(jobA, transcodeManager.GetTranscodingJob("playSessionB"));

            // Client A stops watching: the shared job must survive for client B.
            await transcodeManager.KillTranscodingJobs("deviceA", "playSessionA", _ => false);
            Assert.Same(jobA, transcodeManager.GetTranscodingJob("playSessionB"));

            // The last consumer leaving ends the job for good.
            await transcodeManager.KillTranscodingJobs("deviceB", "playSessionB", _ => false);
            Assert.Null(transcodeManager.GetTranscodingJob("playSessionB"));
        }
        finally
        {
            encodingOptions.EnableSharedTranscodeJob = originalSharedJobs;

            var closeResponse = await client.PostAsync($"LiveStreams/Close?liveStreamId={liveStreamId}", null, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NoContent, closeResponse.StatusCode);

            libraryManager.DeleteItem(video, new DeleteOptions { DeleteFileLocation = false });
            File.Delete(videoPath);
        }
    }

    private static TranscodingJob StartTranscode(ITranscodeManager transcodeManager, StreamState state, string outputPath)
    {
        // OnTranscodeBeginning is the single place where a job is created and registered (both by
        // StartFfMpeg and by the controller paths); invoke it with the same arguments
        // StartFfMpeg passes so the job stands in for a running transcode.
        var method = typeof(TranscodeManagerImpl)
            .GetMethod("OnTranscodeBeginning", BindingFlags.NonPublic | BindingFlags.Instance)!
            ?? throw new InvalidOperationException("TranscodeManager.OnTranscodeBeginning was not found.");

        var job = (TranscodingJob)method.Invoke(
            transcodeManager,
            new object?[]
            {
                outputPath,
                state.Request.PlaySessionId,
                state.MediaSource.LiveStreamId,
                Guid.NewGuid().ToString("N"),
                TranscodingJobType.Hls,
                null,
                state.BaseRequest.DeviceId,
                state,
                new CancellationTokenSource()
            })!;
        return job;
    }

    private static string BuildOutputPath(StreamState state, EncodingOptions encodingOptions)
    {
        // StreamingHelpers.ComputeShareKey is internal to Jellyfin.Api; invoke it reflectively so the
        // test uses the production share-key inputs instead of duplicating them.
        var method = typeof(Jellyfin.Api.Helpers.StreamingHelpers)
            .GetMethod("ComputeShareKey", BindingFlags.NonPublic | BindingFlags.Static)!;
        var filename = (string)method.Invoke(
            null,
            new object?[]
            {
                state,
                ".m3u8",
                encodingOptions.EnableSharedTranscodeJob,
                state.BaseRequest.DeviceId,
                state.Request.PlaySessionId
            })!;
        return Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-integration-tests", filename + ".m3u8");
    }

    /// <summary>
    /// Opens a live stream source through the real MediaInfoController endpoint so the stream
    /// identity both clients use exists in the running server.
    /// </summary>
    private static async Task<string> OpenLiveStreamAsync(HttpClient client, TestLiveStreamMediaSourceProvider provider, string openToken)
    {
        var openResponse = await client.PostAsJsonAsync(
            "LiveStreams/Open",
            new OpenLiveStreamDto { OpenToken = openToken, EnableDirectStream = false },
            JsonDefaults.Options,
            TestContext.Current.CancellationToken);
        if (!openResponse.IsSuccessStatusCode)
        {
            var body = await openResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            throw new InvalidOperationException($"LiveStreams/Open failed: {openResponse.StatusCode} {body}");
        }

        var openPayload = await openResponse.Content.ReadFromJsonAsync<LiveStreamResponse>(JsonDefaults.Options, TestContext.Current.CancellationToken);
        Assert.NotNull(openPayload?.MediaSource);
        var liveStreamId = openPayload!.MediaSource.LiveStreamId;
        Assert.False(string.IsNullOrEmpty(liveStreamId));
        return liveStreamId!;
    }

    private StreamState BuildStreamState(string mediaPath, MediaSourceInfo mediaSource, string deviceId, string playSessionId)
    {
        var state = new StreamState(
            _factory.Services.GetRequiredService<MediaBrowser.Controller.Library.IMediaSourceManager>(),
            TranscodingJobType.Hls,
            _factory.Services.GetRequiredService<ITranscodeManager>())
        {
            MediaPath = mediaPath,
            MediaSource = mediaSource,
            UserAgent = "jellyfin-integration-test/1.0",
            OutputContainer = "ts",
            OutputVideoCodec = "h264",
            OutputAudioCodec = "aac",
            IsInputVideo = true,
            RequestedUrl = $"/videos/{mediaSource.Id}/master.m3u8"
        };

        state.BaseRequest = new StreamingRequestDto
        {
            DeviceId = deviceId,
            PlaySessionId = playSessionId,
            MediaSourceId = mediaSource.Id,
            SegmentContainer = "ts"
        };

        return state;
    }

    /// <summary>
    /// Minimal media source provider that hands out one file-backed source, mirroring what the
    /// LiveTv providers do in production when a client opens a live stream.
    /// </summary>
    private sealed class TestLiveStreamMediaSourceProvider : IMediaSourceProvider
    {
        private readonly string _mediaPath;

        public TestLiveStreamMediaSourceProvider(string mediaPath)
        {
            _mediaPath = mediaPath;
        }

        // MediaSourceManager splits the open token on '_' (provider hash '_' key), so the token
        // must use that delimiter, not ':'.
        public string OpenToken => $"{GetType().FullName!.GetMD5().ToString("N", CultureInfo.InvariantCulture)}_shared-stream";

        public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(MediaBrowser.Controller.Entities.BaseItem item, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
            => Task.FromResult<ILiveStream>(new TestLiveStream(_mediaPath, openToken));
    }

    /// <summary>
    /// Minimal live stream whose media source points at the test file without probing.
    /// </summary>
    private sealed class TestLiveStream : ILiveStream
    {
        public TestLiveStream(string mediaPath, string keyId)
        {
            MediaSource = new MediaSourceInfo
            {
                Id = keyId,
                LiveStreamId = keyId,
                Path = mediaPath,
                Protocol = MediaProtocol.File,
                Container = "mp4",
                SupportsTranscoding = true,
                SupportsDirectStream = false,
                SupportsProbing = false,
                RunTimeTicks = TimeSpan.FromMinutes(2).Ticks
            };
        }

        public int ConsumerCount { get; set; }

        public string OriginalStreamId { get; set; } = string.Empty;

        public string TunerHostId => string.Empty;

        public bool EnableStreamSharing => false;

        public MediaSourceInfo MediaSource { get; set; }

        public string UniqueId => MediaSource.Id;

        public Task Open(CancellationToken openCancellationToken)
            => Task.CompletedTask;

        public Task Close()
            => Task.CompletedTask;

        public Stream GetStream()
            => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
