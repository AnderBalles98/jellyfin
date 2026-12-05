using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IConfigurationManager = MediaBrowser.Common.Configuration.IConfigurationManager;
using TranscodeManagerImpl = MediaBrowser.MediaEncoding.Transcoding.TranscodeManager;

namespace Jellyfin.Api.Tests.Helpers;

/// <summary>
/// Phase 1 (TDD RED) contract tests for the shared transcode job: two clients asking for the same
/// video, audio and subtitle stream must share one FFmpeg process instead of spawning one each.
/// </summary>
/// <remarks>
/// Phase 2 implemented the contract these tests specify: the output path is derived from
/// <see cref="StreamingHelpers.ComputeShareKey"/> (no device/play-session salt), so several clients
/// asking for the same stream land on one <see cref="TranscodingJob"/> whose FFmpeg process is only
/// terminated once the last consumer stops.
/// The subtitle resync half of this contract lives in
/// tests/Jellyfin.Server.Implementations.Tests/SyncPlay/SharedTranscodeSubtitleResyncTests.cs,
/// because that is the project that references Emby.Server.Implementations.
/// </remarks>
public class SharedTranscodeJobTests
{
    private static readonly MethodInfo ComputeShareKeyMethod =
        typeof(StreamingHelpers).GetMethod("ComputeShareKey", BindingFlags.NonPublic | BindingFlags.Static)!;

    // GROUP A - the output path (i.e. the de-facto share key) must depend on the stream, not on the client.

    [Fact]
    public void SameInputs_ProduceSameOutputPath()
    {
        var state = CreateStreamState();

        var first = InvokeComputeShareKey(state);
        var second = InvokeComputeShareKey(CreateStreamState());

        Assert.Equal(first, second);
    }

    [Fact]
    public void DifferentDevice_SameInputs_ProduceSameOutputPath()
    {
        // This used to be the root cause of the duplicate FFmpeg processes: the path was salted
        // with deviceId + playSessionId, so two clients asking for the exact same stream never
        // shared. The share key must not depend on the client, so identical stream inputs produce
        // the same key regardless of the requesting device (BaseRequest.DeviceId differs here).
        var state = CreateStreamState();
        state.BaseRequest.DeviceId = "deviceB";

        var first = InvokeComputeShareKey(CreateStreamState());
        var second = InvokeComputeShareKey(state);

        Assert.Equal(first, second);
    }

    // A3 to A5 pin the other half of decision D1=C: the key may only separate streams, never clients.
    // They are expressed against ComputeShareKey, the isolated home of the share-key inputs, so they
    // keep guarding stream separation as the key evolves.

    [Fact]
    public void DifferentAudio_ProducesDifferentShareKey()
    {
        var firstAudio = CreateStreamState(audioStreamIndex: 0);
        var secondAudio = CreateStreamState(audioStreamIndex: 1);

        Assert.NotEqual(
            InvokeComputeShareKey(firstAudio),
            InvokeComputeShareKey(secondAudio));
    }

    [Fact]
    public void DifferentSubtitle_ProducesDifferentShareKey()
    {
        var noSubtitle = CreateStreamState(subtitleStreamIndex: null);
        var withSubtitle = CreateStreamState(subtitleStreamIndex: 3);

        Assert.NotEqual(
            InvokeComputeShareKey(noSubtitle),
            InvokeComputeShareKey(withSubtitle));
    }

    [Fact]
    public void DifferentVideoProfile_ProducesDifferentShareKey()
    {
        var high = CreateStreamState(width: 1920, height: 1080);
        var low = CreateStreamState(width: 1280, height: 720);

        Assert.NotEqual(
            InvokeComputeShareKey(high),
            InvokeComputeShareKey(low));
    }

    [Fact]
    public void DifferentUserAgent_ProducesDifferentShareKey()
    {
        // The user agent influences the transcode output (segment lengths, audio channel and
        // bitrate decisions), so it stays part of the key even though the device and play session
        // salts are gone.
        var android = CreateStreamState();
        var web = CreateStreamState();
        web.UserAgent = "jellyfin-web/10.10";

        Assert.NotEqual(
            InvokeComputeShareKey(android),
            InvokeComputeShareKey(web));
    }

    // GROUP A2 - the EnableSharedTranscodeJob feature flag decides whether the key still carries the
    // client salts: off reproduces the legacy per-client path, on drops them so clients share.

    [Fact]
    public void LegacyMode_FlagOff_DifferentDevice_ProducesDifferentOutputPath()
    {
        // With EnableSharedTranscodeJob disabled the share key must stay salted with deviceId and
        // playSessionId, so two clients asking for the same stream get separate paths (legacy).
        var deviceA = CreateStreamState();
        var deviceB = CreateStreamState();
        deviceB.BaseRequest.DeviceId = "deviceB";
        deviceB.Request.PlaySessionId = "playSessionB";

        Assert.NotEqual(
            InvokeComputeShareKey(deviceA, sharedJobsEnabled: false),
            InvokeComputeShareKey(deviceB, sharedJobsEnabled: false));
    }

    [Fact]
    public void SharedMode_FlagOn_DifferentDevice_ProducesSameOutputPath()
    {
        // With EnableSharedTranscodeJob enabled the client salts drop out of the key again, so the
        // two clients collapse onto the same output path and share one FFmpeg job.
        var deviceA = CreateStreamState();
        var deviceB = CreateStreamState();
        deviceB.BaseRequest.DeviceId = "deviceB";
        deviceB.Request.PlaySessionId = "playSessionB";

        Assert.Equal(
            InvokeComputeShareKey(deviceA, sharedJobsEnabled: true),
            InvokeComputeShareKey(deviceB, sharedJobsEnabled: true));
    }

    // GROUP B - a shared job needs a reference count so that one client leaving does not kill it.

    [Fact]
    public void SecondClient_SameShareKey_ReusesJob()
    {
        // Two clients asking for the same share key get one job: the output path already collides,
        // so the second OnTranscodeBeginRequest must find that job instead of starting a new one.
        using var manager = CreateTranscodeManager();
        var outputPath = Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-tests", "shared-job.m3u8");

        var firstJob = CreateRegisteredJob(manager, outputPath, "deviceA", "playSessionA");
        var reusedJob = manager.OnTranscodeBeginRequest(outputPath, TranscodingJobType.Hls);

        Assert.NotNull(reusedJob);
        Assert.Same(firstJob, reusedJob);
        Assert.Equal(2, reusedJob!.ActiveRequestCount);
    }

    [Fact]
    public async Task StopOneClient_DoesNotKillSharedJob()
    {
        // One of two consumers leaves: the request count drops but the process must stay alive.
        using var manager = CreateTranscodeManager();
        var outputPath = Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-tests", "shared-job-stop-one.m3u8");

        var job = CreateRegisteredJob(manager, outputPath, "deviceA", "playSessionA");
        using var process = StartDummyProcess();
        job.Process = process;
        manager.RegisterTranscodingConsumer(job, "deviceB", "playSessionB");
        Assert.Equal(2, job.ActiveRequestCount);

        manager.UnregisterTranscodingConsumer("deviceA", "playSessionA");
        manager.OnTranscodeEndRequest(job);

        Assert.Equal(1, job.ActiveRequestCount);
        Assert.False(job.HasExited);
        await Assert.ThrowsAnyAsync<TimeoutException>(
            () => process.WaitForExitAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken)).ConfigureAwait(true);
    }

    [Fact]
    public async Task StopLastClient_KillsSharedJob()
    {
        // The last consumer leaving must terminate the FFmpeg process (HasExited flips via the
        // process Exited handler, exactly as in production).
        using var manager = CreateTranscodeManager();
        var outputPath = Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-tests", "shared-job-stop-last.m3u8");

        var job = CreateRegisteredJob(manager, outputPath, "deviceA", "playSessionA");
        using var process = StartDummyProcess();
        job.Process = process;
        process.Exited += (_, _) => job.HasExited = true;
        manager.RegisterTranscodingConsumer(job, "deviceB", "playSessionB");
        Assert.Equal(2, job.ActiveRequestCount);

        // One consumer leaves while the other keeps watching: nothing may be killed yet.
        await manager.KillTranscodingJobs("deviceA", "playSessionA", _ => true).ConfigureAwait(true);
        Assert.False(process.HasExited);
        Assert.Equal(1, job.ActiveRequestCount);

        // The last consumer leaving terminates the FFmpeg process.
        await manager.KillTranscodingJobs("deviceB", "playSessionB", _ => true).ConfigureAwait(true);

        // Consumer teardown owns the count; the process must be gone.
        Assert.Equal(0, job.ActiveRequestCount);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task KillTranscodingJobs_WithSharedJob_OnlyRemovesConsumer()
    {
        // BLOCKER regression: when two clients stop the same shared job, the first client to stop
        // must not tear down the transcode the other one is still watching; only the last consumer
        // may kill the process.
        using var manager = CreateTranscodeManager();
        var outputPath = Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-tests", "shared-job-kill.m3u8");

        var job = CreateRegisteredJob(manager, outputPath, "deviceA", "playSessionA");
        using var process = StartDummyProcess();
        job.Process = process;
        manager.RegisterTranscodingConsumer(job, "deviceB", "playSessionB");

        // The first client stops: unregister it, then kill. The kill must find the job still
        // consumed by deviceB and leave the process running.
        await manager.KillTranscodingJobs("deviceA", "playSessionA", _ => true).ConfigureAwait(true);

        // deviceA left, deviceB keeps watching: one consumer remains and the job is untouched. The
        // job keeps the play session id of its original starter (deviceA), and is also resolvable by
        // the play session id of any registered consumer (deviceB).
        Assert.Equal(1, job.ActiveRequestCount);
        Assert.False(process.HasExited);
        Assert.Same(job, manager.GetTranscodingJob("playSessionA"));
        Assert.Same(job, manager.GetTranscodingJob("playSessionB"));

        // Once the last consumer stops, the kill goes through.
        await manager.KillTranscodingJobs("deviceB", "playSessionB", _ => true).ConfigureAwait(true);

        Assert.True(process.HasExited);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(process.HasExited);
        Assert.Null(manager.GetTranscodingJob("playSessionA"));
        Assert.Null(manager.GetTranscodingJob("playSessionB"));
    }

    /// <summary>
    /// Builds a TranscodeManager over stub dependencies, with a real IServerConfigurationManager so
    /// the transcode folder exists for the constructor's cache cleanup.
    /// </summary>
    private static TranscodeManagerImpl CreateTranscodeManager()
    {
        var encodingOptions = new EncodingOptions
        {
            TranscodingTempPath = Path.Combine(Path.GetTempPath(), "jellyfin-shared-transcode-tests")
        };

        // GetEncodingOptions()/GetTranscodePath() are extension methods that read the "encoding"
        // section, so the stub only supplies that section's inputs.
        var serverConfigurationManager = new Mock<IServerConfigurationManager>();
        serverConfigurationManager.Setup(c => c.GetConfiguration("encoding")).Returns(encodingOptions);
        serverConfigurationManager.Setup(c => c.CommonApplicationPaths).Returns(new Mock<IApplicationPaths>().Object);

        return new TranscodeManagerImpl(
            NullLoggerFactory.Instance,
            new Mock<IFileSystem>().Object,
            new Mock<IApplicationPaths>().Object,
            serverConfigurationManager.Object,
            new Mock<IUserManager>().Object,
            new Mock<ISessionManager>().Object,
            new MediaBrowser.Controller.MediaEncoding.EncodingHelper(
                new Mock<IApplicationPaths>().Object,
                new Mock<IMediaEncoder>().Object,
                new Mock<ISubtitleEncoder>().Object,
                new Mock<IConfiguration>().Object,
                new Mock<IConfigurationManager>().Object,
                new Mock<IPathManager>().Object),
            new Mock<IMediaEncoder>().Object,
            new Mock<IMediaSourceManager>().Object,
            new Mock<IAttachmentExtractor>().Object);
    }

    /// <summary>
    /// Registers a live-transcode job exactly as production does: OnTranscodeBeginning runs inside
    /// StartFfMpeg, but the FFmpeg process is not started, so the job stands in for a running one.
    /// </summary>
    private static TranscodingJob CreateRegisteredJob(TranscodeManagerImpl manager, string outputPath, string deviceId, string playSessionId)
    {
        var state = CreateStreamState();
        state.Request.PlaySessionId = playSessionId;
        state.MediaSource = new MediaSourceInfo { Id = Guid.NewGuid().ToString("N") };

        var onTranscodeBeginning = typeof(MediaBrowser.MediaEncoding.Transcoding.TranscodeManager)
            .GetMethod("OnTranscodeBeginning", BindingFlags.NonPublic | BindingFlags.Instance)!;

        return (TranscodingJob)onTranscodeBeginning.Invoke(
            manager,
            new object?[]
            {
                outputPath,
                playSessionId,
                null,
                Guid.NewGuid().ToString("N"),
                TranscodingJobType.Hls,
                null,
                deviceId,
                state,
                new CancellationTokenSource()
            })!;
    }

    private static Process StartDummyProcess()
    {
        // A stand-in for the FFmpeg process: long enough to observe, killed via the same stdin
        // "q" quit command the production TranscodingJob.Stop() sends, then force-killed.
        var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            WindowStyle = ProcessWindowStyle.Hidden
        })!;
        process.EnableRaisingEvents = true;
        return process;
    }

    /// <summary>
    /// Invokes the internal StreamingHelpers.ComputeShareKey, the isolated home of the share key.
    /// The deviceId/playSessionId parameters the old path hash took are gone on purpose: the key
    /// must depend on the stream, never on the client.
    /// </summary>
    private static string InvokeComputeShareKey(StreamState state, bool sharedJobsEnabled = true)
        => (string)ComputeShareKeyMethod.Invoke(
            null,
            new object?[] { state, ".m3u8", sharedJobsEnabled, state.BaseRequest.DeviceId, state.Request.PlaySessionId })!;

    private static StreamState CreateStreamState(
        int? audioStreamIndex = 0,
        int? subtitleStreamIndex = null,
        int width = 1920,
        int height = 1080)
    {
        var state = new StreamState(
            new Mock<IMediaSourceManager>().Object,
            TranscodingJobType.Hls,
            new Mock<ITranscodeManager>().Object)
        {
            MediaPath = "/mnt/media/movie.mkv",
            UserAgent = "jellyfin-android/10.9",
            OutputVideoCodec = "h264",
            OutputAudioCodec = "aac",
            InputContainer = "mkv",
            OutputContainer = "ts"
        };

        state.BaseRequest = new StreamingRequestDto
        {
            DeviceId = "deviceA",
            AudioStreamIndex = audioStreamIndex,
            SubtitleStreamIndex = subtitleStreamIndex,
            MaxWidth = width,
            MaxHeight = height
        };

        state.VideoStream = new MediaStream
        {
            Index = 0,
            Type = MediaStreamType.Video,
            Codec = "hevc",
            Width = width,
            Height = height
        };

        return state;
    }
}
