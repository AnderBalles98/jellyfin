using System;
using System.Globalization;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Constants;
using Jellyfin.Api.Helpers;
using Jellyfin.Api.Models.StreamingDtos;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Exceptions;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using IConfiguration = Microsoft.Extensions.Configuration.IConfiguration;
using IConfigurationManager = MediaBrowser.Common.Configuration.IConfigurationManager;

namespace Jellyfin.Api.Tests.Helpers
{
    public static class DynamicHlsHelperTests
    {
        [Theory]
        [MemberData(nameof(GetVttTimestampMapMpegts_Success_TestData))]
        public static void GetVttTimestampMapMpegts_Success(string? segmentContainer, long expected)
        {
            Assert.Equal(expected, DynamicHlsHelper.GetVttTimestampMapMpegts(segmentContainer));
        }

        public static TheoryData<string?, long> GetVttTimestampMapMpegts_Success_TestData()
        {
            var data = new TheoryData<string?, long>();
            data.Add(null, 900000);
            data.Add(string.Empty, 900000);
            data.Add("ts", 900000);
            data.Add("mp4", 0);
            data.Add("MP4", 0);
            return data;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Transcoding permission tests for Videos/{itemId}/master.m3u8.
        //
        // MediaInfoController (F12a) already stops advertising a TranscodingUrl the user may not use, but a client
        // that still asks for the HLS playlist directly reaches DynamicHlsHelper.GetMasterHlsPlaylist, which builds
        // and returns the master playlist with a 200. The rejection for the same situation only happens much later,
        // when the client requests a segment and TranscodeManager.StartFfMpeg throws UserVisibleException
        // (which Jellyfin.Api's ExceptionMiddleware maps to HTTP 400 and whose message it exposes verbatim).
        //
        // Contract under test: when the user may not transcode video and the selected output video codec is not
        // "copy", the master playlist must not be produced at all; it must fail with UserVisibleException, before
        // any segment is requested.
        //
        // Strategy: the whole path is exercised through the public GetMasterHlsPlaylist entry point that
        // DynamicHlsController.GetMasterHlsVideoPlaylist calls, because the permission decision belongs to the
        // playlist generation and not to a separately callable predicate. Only the collaborators are mocked; the
        // real StreamingHelpers.GetStreamingState and the real EncodingHelper run, so the decision is taken on the
        // StreamState production actually builds. Every dependency of GetStreamingState is configured so it can
        // complete, which makes the only possible outcomes the returned playlist or the expected exception.
        //
        // Request shape: the source codec and the output codec the client asks for are a pair that cannot be
        // stream copied, because the source codec is absent from the supported output list. EncodingHelper then
        // keeps the transcode target instead of degrading the job to "copy". That is exactly the state
        // TranscodeManager.StartFfMpeg rejects and the state the master playlist must reject too.
        //
        // Asking for the source codec as the output codec would not exercise the rejection: AttachMediaSourceInfo
        // overwrites the requested codec with the selected output codec, so source and output match and the request
        // is a legitimate remux that must still be served.
        // ---------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("hevc", "h264", "HEVC", false)] // HEVC source re-encoded to H.264 must be rejected
        [InlineData("av1", "h264", "AV1", false)] // AV1 source re-encoded to H.264 must be rejected
        public static async Task GetMasterHlsPlaylist_VideoTranscodingDeniedOutputCodecNotCopy_ThrowsUserVisibleException(
            string sourceVideoCodec,
            string outputVideoCodec,
            string expectedCodecName,
            bool videoTranscodingAllowed)
        {
            var user = CreateUser(videoTranscodingAllowed);

            var exception = await Assert.ThrowsAsync<UserVisibleException>(
                () => RequestMasterPlaylist(user, sourceVideoCodec, outputVideoCodec)).ConfigureAwait(true);

            // The message must name the source format so the user knows what to enable, and it must not leak internals.
            Assert.Contains(expectedCodecName, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("ffmpeg", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public static async Task GetMasterHlsPlaylist_VideoTranscodingAllowedAndOutputCodecNotCopy_ReturnsPlaylist()
        {
            // No-regression guard for the allowed case: a user with the video transcoding permission must still get
            // the master playlist, so the new rejection may only trigger on the missing permission.
            var user = CreateUser(videoTranscodingAllowed: true);

            var result = await RequestMasterPlaylist(user, "h264").ConfigureAwait(true);

            var fileResult = Assert.IsAssignableFrom<FileContentResult>(result);
            Assert.Contains("#EXTM3U", Encoding.UTF8.GetString(fileResult.FileContents), StringComparison.Ordinal);
        }

        [Fact]
        public static async Task GetMasterHlsPlaylist_VideoTranscodingDeniedAndOutputCodecCopy_ReturnsPlaylist()
        {
            // No-regression guard for remuxing: copying the video stream does not re-encode it, so a user without the
            // video transcoding permission must still be served the playlist (only the audio track is re-encoded).
            var user = CreateUser(videoTranscodingAllowed: false);

            var result = await RequestMasterPlaylist(user, "copy").ConfigureAwait(true);

            var fileResult = Assert.IsAssignableFrom<FileContentResult>(result);
            Assert.Contains("#EXTM3U", Encoding.UTF8.GetString(fileResult.FileContents), StringComparison.Ordinal);
        }

        /// <summary>
        /// Builds the real <see cref="DynamicHlsHelper"/> over mocked collaborators and asks it for the master
        /// playlist, exactly as DynamicHlsController.GetMasterHlsVideoPlaylist does. The returned task is not awaited
        /// so that callers can assert on the exception instead of unwrapping an aggregate.
        /// </summary>
        /// <param name="user">The requesting user, carrying the playback permissions under test.</param>
        /// <param name="requestedVideoCodec">The video codec the client asked to receive, used as the source codec too.</param>
        /// <returns>The task returned by <see cref="DynamicHlsHelper.GetMasterHlsPlaylist"/>.</returns>
        private static Task<ActionResult> RequestMasterPlaylist(User user, string requestedVideoCodec)
            => RequestMasterPlaylist(user, requestedVideoCodec, requestedVideoCodec);

        /// <summary>
        /// Builds the master playlist request with a source codec that differs from the requested output codec, so the
        /// video cannot be stream copied.
        /// </summary>
        /// <param name="user">The requesting user, carrying the playback permissions under test.</param>
        /// <param name="sourceVideoCodec">The video codec of the media source.</param>
        /// <param name="requestedVideoCodec">The video codec the client asked to receive.</param>
        /// <returns>The task returned by <see cref="DynamicHlsHelper.GetMasterHlsPlaylist"/>.</returns>
        private static Task<ActionResult> RequestMasterPlaylist(User user, string sourceVideoCodec, string requestedVideoCodec)
        {
            var itemId = Guid.NewGuid();
            var mediaSource = CreateMediaSource(itemId, sourceVideoCodec);

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), false, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new[] { mediaSource });

            var userManager = new Mock<IUserManager>();
            userManager.Setup(x => x.GetUserById(user.Id)).Returns(user);

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById<BaseItem>(itemId)).Returns(new Movie { Id = itemId });

            var encodingHelper = CreateEncodingHelper();

            var httpContext = new DefaultHttpContext
            {
                User = CreateClaimsPrincipal(user)
            };
            httpContext.Request.Method = HttpMethods.Get;
            httpContext.Request.Path = $"/Videos/{itemId:N}/master.m3u8";
            httpContext.Request.QueryString = new QueryString(
                "?mediaSourceId=" + mediaSource.Id
                + "&videoCodec=" + requestedVideoCodec
                + "&audioCodec=aac"
                + "&deviceId=test-device"
                + "&playSessionId=test-play-session");

            var httpContextAccessor = new Mock<IHttpContextAccessor>();
            httpContextAccessor.SetupGet(x => x.HttpContext).Returns(httpContext);

            var helper = new DynamicHlsHelper(
                libraryManager.Object,
                userManager.Object,
                mediaSourceManager.Object,
                CreateServerConfigurationManager(),
                Mock.Of<IMediaEncoder>(),
                Mock.Of<ITranscodeManager>(),
                Mock.Of<INetworkManager>(),
                Mock.Of<ILogger<DynamicHlsHelper>>(),
                httpContextAccessor.Object,
                encodingHelper,
                Mock.Of<ITrickplayManager>());

            var streamingRequest = new HlsVideoRequestDto
            {
                Id = itemId,
                MediaSourceId = mediaSource.Id,
                VideoCodec = requestedVideoCodec,
                AudioCodec = "aac",
                DeviceId = "test-device",
                PlaySessionId = "test-play-session",
                // The source codec is not in the supported output list, so the requested output codec is what makes
                // this a transcode rather than a remux.
                AllowVideoStreamCopy = true,
                AllowAudioStreamCopy = true,
                EnableAutoStreamCopy = true,
                SubtitleMethod = SubtitleDeliveryMethod.External,
                Context = EncodingContext.Streaming
            };

            return helper.GetMasterHlsPlaylist(TranscodingJobType.Hls, streamingRequest, enableAdaptiveBitrateStreaming: false);
        }

        private static User CreateUser(bool videoTranscodingAllowed)
        {
            var user = new User(
                "hlspolicytest",
                "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
                "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
            user.AddDefaultPermissions();
            user.AddDefaultPreferences();
            user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, videoTranscodingAllowed);
            return user;
        }

        /// <summary>
        /// Creates a single video source in the given codec. Callers pair it with a different output codec, so the
        /// video stream has to be re-encoded and the resulting output codec is never "copy".
        /// </summary>
        /// <param name="itemId">The id of the owning item.</param>
        /// <param name="sourceVideoCodec">The video codec of the media source.</param>
        /// <returns>The media source handed to the streaming state.</returns>
        private static MediaSourceInfo CreateMediaSource(Guid itemId, string sourceVideoCodec)
        {
            return new MediaSourceInfo
            {
                Id = itemId.ToString("N", CultureInfo.InvariantCulture),
                Name = "HLS policy test source",
                Protocol = MediaProtocol.File,
                Path = "/media/movies/hls-policy-test.mkv",
                Container = "mkv",
                Bitrate = 8_000_000,
                RunTimeTicks = 60_000_000_000,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                MediaStreams =
                [
                    new MediaStream
                    {
                        Type = MediaStreamType.Video,
                        Index = 0,
                        Codec = sourceVideoCodec,
                        Width = 1920,
                        Height = 1080,
                        BitRate = 6_000_000,
                        IsDefault = true
                    },
                    new MediaStream
                    {
                        Type = MediaStreamType.Audio,
                        Index = 1,
                        Codec = "aac",
                        Channels = 2,
                        BitRate = 192_000,
                        IsDefault = true
                    }
                ]
            };
        }

        private static ClaimsPrincipal CreateClaimsPrincipal(User user)
        {
            var claims = new[]
            {
                new Claim(InternalClaimTypes.UserId, user.Id.ToString("N", CultureInfo.InvariantCulture)),
                new Claim(InternalClaimTypes.DeviceId, "test-device"),
                new Claim(InternalClaimTypes.Token, "hls-policy-test-token")
            };

            return new ClaimsPrincipal(new ClaimsIdentity(claims));
        }

        /// <summary>
        /// Creates the real <see cref="EncodingHelper"/> over mocks. Its stream selection, stream copy decision and
        /// bitrate normalisation all run for real; only the encoder probe and the application paths it never reaches
        /// on this code path are faked.
        /// </summary>
        /// <returns>The encoding helper.</returns>
        private static EncodingHelper CreateEncodingHelper()
        {
            var mediaEncoder = new Mock<IMediaEncoder>();
            mediaEncoder.Setup(x => x.CanEncodeToAudioCodec(It.IsAny<string>())).Returns(true);
            mediaEncoder.Setup(x => x.CanEncodeToSubtitleCodec(It.IsAny<string>())).Returns(true);

            var configurationManager = new Mock<IConfigurationManager>();
            configurationManager.Setup(x => x.GetConfiguration(It.IsAny<string>())).Returns(new NetworkConfiguration());

            return new EncodingHelper(
                Mock.Of<IApplicationPaths>(),
                mediaEncoder.Object,
                Mock.Of<ISubtitleEncoder>(),
                Mock.Of<IConfiguration>(),
                configurationManager.Object,
                Mock.Of<IPathManager>());
        }

        private static IServerConfigurationManager CreateServerConfigurationManager()
        {
            var serverConfigurationManager = new Mock<IServerConfigurationManager>();
            // GetEncodingOptions (and GetTranscodePath on top of it) are extensions over GetConfiguration, so they are
            // driven through the encoding options object instead of being mocked. The transcode folder is pointed at
            // the OS temp directory that already exists, so the helper never creates anything on disk.
            serverConfigurationManager
                .Setup(x => x.GetConfiguration(It.IsAny<string>()))
                .Returns(new EncodingOptions { TranscodingTempPath = Path.GetTempPath() });
            serverConfigurationManager.SetupGet(x => x.Configuration).Returns(new ServerConfiguration());

            // GetTranscodePath also asks the application paths to verify/create the folder marker; the mock keeps
            // that off the filesystem.
            var applicationPaths = new Mock<IApplicationPaths>();
            applicationPaths.SetupGet(x => x.CachePath).Returns(Path.GetTempPath());
            serverConfigurationManager.SetupGet(x => x.CommonApplicationPaths).Returns(applicationPaths.Object);
            return serverConfigurationManager.Object;
        }
    }
}
