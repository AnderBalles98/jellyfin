using System;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Constants;
using Jellyfin.Api.Helpers;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers
{
    public class MediaInfoHelperTests
    {
        private const string LiveStreamFilesPath = "/LiveTv/LiveStreamFiles/abc/stream.ts";

        private static MediaInfoHelper CreateHelper(
            IMediaSourceManager? mediaSourceManager = null,
            IServerApplicationHost? appHost = null,
            string baseUrl = "")
        {
            var serverConfigurationManager = new Mock<IServerConfigurationManager>();
            serverConfigurationManager
                .Setup(x => x.GetConfiguration(It.IsAny<string>()))
                .Returns(new NetworkConfiguration { BaseUrl = baseUrl });

            return new MediaInfoHelper(
                Mock.Of<IUserManager>(),
                Mock.Of<ILibraryManager>(),
                mediaSourceManager ?? Mock.Of<IMediaSourceManager>(),
                Mock.Of<IMediaEncoder>(),
                serverConfigurationManager.Object,
                Mock.Of<ILogger<MediaInfoHelper>>(),
                Mock.Of<INetworkManager>(),
                Mock.Of<IDeviceManager>(),
                appHost ?? Mock.Of<IServerApplicationHost>());
        }

        private static MediaSourceInfo CreateSource(Guid itemId, int bitrate, bool supportsDirectPlay = true)
        {
            return new MediaSourceInfo
            {
                Id = itemId.ToString("N", CultureInfo.InvariantCulture),
                Protocol = MediaProtocol.File,
                Bitrate = bitrate,
                SupportsDirectPlay = supportsDirectPlay,
                SupportsDirectStream = true,
                SupportsTranscoding = true
            };
        }

        [Fact]
        public void SortMediaSources_PreferredItemExceedsBitrate_StaysDefault()
        {
            // The version the user was watching (the queried item) must stay the default
            // even when a sibling version fits the bitrate limit better, since the resume
            // position belongs to that exact version.
            var preferredItemId = Guid.NewGuid();
            var preferredSource = CreateSource(preferredItemId, bitrate: 80_000_000, supportsDirectPlay: false);
            var siblingSource = CreateSource(Guid.NewGuid(), bitrate: 8_000_000);

            var result = new PlaybackInfoResponse
            {
                MediaSources = [siblingSource, preferredSource]
            };

            CreateHelper().SortMediaSources(result, maxBitrate: 20_000_000, preferredItemId);

            Assert.Equal(preferredSource.Id, result.MediaSources[0].Id);
        }

        [Fact]
        public void SortMediaSources_NoPreferredItem_OrdersByPlayability()
        {
            var directPlay = CreateSource(Guid.NewGuid(), bitrate: 8_000_000);
            var transcodeOnly = CreateSource(Guid.NewGuid(), bitrate: 8_000_000, supportsDirectPlay: false);
            transcodeOnly.SupportsDirectStream = false;

            var result = new PlaybackInfoResponse
            {
                MediaSources = [transcodeOnly, directPlay]
            };

            CreateHelper().SortMediaSources(result, maxBitrate: 20_000_000);

            Assert.Equal(directPlay.Id, result.MediaSources[0].Id);
        }

        [Fact]
        public void SortMediaSources_PreferredIdNotInSources_KeepsPlayabilityOrder()
        {
            var directPlay = CreateSource(Guid.NewGuid(), bitrate: 8_000_000);
            var transcodeOnly = CreateSource(Guid.NewGuid(), bitrate: 8_000_000, supportsDirectPlay: false);
            transcodeOnly.SupportsDirectStream = false;

            var result = new PlaybackInfoResponse
            {
                MediaSources = [transcodeOnly, directPlay]
            };

            CreateHelper().SortMediaSources(result, maxBitrate: 20_000_000, Guid.NewGuid());

            Assert.Equal(directPlay.Id, result.MediaSources[0].Id);
        }

        [Fact]
        public async Task GetPlaybackInfo_ExistingLiveStream_RewritesReturnedCloneOnly()
        {
            const string LocalPath = "http://172.19.0.3:8096" + LiveStreamFilesPath;

            var sharedLiveSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = LocalPath,
                LiveStreamId = "livestream-1"
            };

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.GetLiveStream(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(sharedLiveSource);

            var appHost = new Mock<IServerApplicationHost>();
            appHost.Setup(x => x.GetSmartApiUrl(It.IsAny<HttpRequest>())).Returns("https://media.example.com");

            var helper = CreateHelper(mediaSourceManager: mediaSourceManager.Object, appHost: appHost.Object);

            var result = await helper.GetPlaybackInfo(new Movie(), null, Mock.Of<HttpRequest>(), liveStreamId: "live-1").ConfigureAwait(true);

            Assert.Equal("https://media.example.com" + LiveStreamFilesPath, result.MediaSources[0].Path);

            // The shared instance handed back by GetLiveStream must remain untouched; only the clone in the response may be rewritten.
            Assert.Equal(LocalPath, sharedLiveSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_RewritesReturnedLiveStreamPath()
        {
            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = "http://127.0.0.1:8096" + LiveStreamFilesPath,
                LiveStreamId = "livestream-1"
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "https://public.example.com");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal("https://public.example.com" + LiveStreamFilesPath, response.MediaSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_ExternalDockerBridgeBehindReverseProxy_UsesPublishedUrl()
        {
            const string LocalPath = "http://172.23.0.5:8096" + LiveStreamFilesPath;

            // Represents the instance MediaSourceManager keeps for its own bookkeeping; the helper never sees it
            // and must not be able to affect it.
            var localSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = LocalPath,
                LiveStreamId = "livestream-1"
            };

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.OpenLiveStream(It.IsAny<LiveStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    // Mirrors production: MediaSourceManager.OpenLiveStream hands back its own instance, so what the
                    // helper mutates must be a deserialized copy, never localSource itself.
                    var clone = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.SerializeToUtf8Bytes(localSource))!;
                    return new LiveStreamResponse(clone);
                });

            var appHost = new Mock<IServerApplicationHost>();
            appHost.Setup(x => x.GetSmartApiUrl(It.IsAny<HttpRequest>())).Returns("https://jellyfin.example.com");

            var helper = CreateHelper(mediaSourceManager: mediaSourceManager.Object, appHost: appHost.Object);

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal("https://jellyfin.example.com" + LiveStreamFilesPath, response.MediaSource.Path);

            // The mock now actually derives its response from localSource, so this assertion is meaningful:
            // rewriting the returned clone must never mutate the object localSource represents.
            Assert.Equal(LocalPath, localSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_ForeignHostWithLiveStreamFilesRoute_PathUnchanged()
        {
            // A plugin or remote source can expose a path that happens to match the /LiveTv/LiveStreamFiles/
            // route shape without actually being hosted by this server. Only opened streams (which always
            // carry a LiveStreamId) are eligible for rewriting.
            const string ForeignPath = "https://other-server:8096" + LiveStreamFilesPath;

            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = ForeignPath
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "https://media.example.com");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal(ForeignPath, response.MediaSource.Path);
        }

        [Theory]
        [InlineData(MediaProtocol.Http, "http://192.168.1.50:5004/live/channel1.ts")]
        [InlineData(MediaProtocol.File, "/media/livetv/buffer/abc/stream.ts")]
        [InlineData(MediaProtocol.Http, "http://172.19.0.3:8096/Videos/abc/stream.ts")]
        [InlineData(MediaProtocol.Http, "http://172.19.0.3:8096/library/movie.strm")]
        public async Task OpenMediaSource_NotAPublishableLiveStreamFilesPath_PathUnchanged(MediaProtocol protocol, string path)
        {
            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = protocol,
                Path = path
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "https://media.example.com");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal(path, response.MediaSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_BaseUrlConfigured_RewritesWithBaseUrlPrefix()
        {
            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
                LiveStreamId = "livestream-1"
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "https://media.example.com/jellyfin", "/jellyfin");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal("https://media.example.com/jellyfin" + LiveStreamFilesPath, response.MediaSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_BaseUrlSegmentMismatch_PathUnchanged()
        {
            const string LocalPath = "http://172.19.0.3:8096/jellyfin2" + LiveStreamFilesPath;

            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = LocalPath
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "https://media.example.com/jellyfin", "/jellyfin");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal(LocalPath, response.MediaSource.Path);
        }

        [Fact]
        public async Task OpenMediaSource_ExplicitPortOverrideWithBaseUrl_RewritesToOverrideHostAndPort()
        {
            // Mirrors NetworkManager.GetBindAddress resolving a "internal=myhost:8097" override: the smart API
            // URL carries an explicit non-default port alongside the configured BaseUrl.
            var mediaSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
                LiveStreamId = "livestream-1"
            };

            var helper = CreateOpenMediaSourceHelper(mediaSource, "http://myhost:8097/jellyfin", "/jellyfin");

            var response = await helper.OpenMediaSource(new DefaultHttpContext(), new LiveStreamRequest()).ConfigureAwait(true);

            Assert.Equal("http://myhost:8097/jellyfin" + LiveStreamFilesPath, response.MediaSource.Path);
        }

        [Fact]
        public async Task GetPlaybackInfo_TwoRequestsForSharedLiveStream_ReceiveIndependentSmartApiBases()
        {
            const string LocalPath = "http://172.19.0.3:8096" + LiveStreamFilesPath;

            // Both requests resolve the same live stream; the manager hands back its own shared instance each time.
            var sharedLiveSource = new MediaSourceInfo
            {
                Id = "abc",
                Protocol = MediaProtocol.Http,
                Path = LocalPath,
                LiveStreamId = "livestream-1"
            };

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.GetLiveStream(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(sharedLiveSource);

            var requestA = new DefaultHttpContext().Request;
            var requestB = new DefaultHttpContext().Request;

            var appHost = new Mock<IServerApplicationHost>();
            appHost.Setup(x => x.GetSmartApiUrl(requestA)).Returns("https://a.example.com");
            appHost.Setup(x => x.GetSmartApiUrl(requestB)).Returns("https://b.example.com");

            var helper = CreateHelper(mediaSourceManager: mediaSourceManager.Object, appHost: appHost.Object);

            var resultA = await helper.GetPlaybackInfo(new Movie(), null, requestA, liveStreamId: "live-1").ConfigureAwait(true);
            var resultB = await helper.GetPlaybackInfo(new Movie(), null, requestB, liveStreamId: "live-1").ConfigureAwait(true);

            Assert.Equal("https://a.example.com" + LiveStreamFilesPath, resultA.MediaSources[0].Path);
            Assert.Equal("https://b.example.com" + LiveStreamFilesPath, resultB.MediaSources[0].Path);

            // Neither request's rewrite may leak into the other's response or into the shared instance.
            Assert.NotEqual(resultA.MediaSources[0].Path, resultB.MediaSources[0].Path);
            Assert.Equal(LocalPath, sharedLiveSource.Path);
        }

        [Fact]
        public async Task GetPlaybackInfo_AutoOpenLiveStreamFlow_MergedOpenedSourceHasRewrittenPath()
        {
            // Reproduces MediaInfoController.GetPostedPlaybackInfo's AutoOpenLiveStream branch (~line 220-246):
            // it picks the RequiresOpening source out of GetPlaybackInfo's result, calls OpenMediaSource, then
            // merges by replacing result.MediaSources with the opened source. Building a full controller fixture
            // is impractical (it pulls in many unrelated dependencies), so this test drives the same two helper
            // calls the controller makes and asserts the merged source is the rewritten one.
            var itemId = Guid.NewGuid();
            var sourceId = itemId.ToString("N", CultureInfo.InvariantCulture);

            // The pre-open placeholder source carries a different local path than the one OpenMediaSource
            // eventually returns, so the final assertion can prove the merge picked up the freshly opened
            // source rather than the stale placeholder.
            var requiresOpeningSource = new MediaSourceInfo
            {
                Id = sourceId,
                Protocol = MediaProtocol.Http,
                Path = "http://172.19.0.3:8096/LiveTv/LiveStreamFiles/placeholder/stream.ts",
                RequiresOpening = true,
                LiveStreamId = string.Empty
            };

            var openedSource = new MediaSourceInfo
            {
                Id = sourceId,
                Protocol = MediaProtocol.Http,
                Path = "http://172.19.0.3:8096" + LiveStreamFilesPath,
                LiveStreamId = "livestream-1"
            };

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), true, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new[] { requiresOpeningSource });
            mediaSourceManager
                .Setup(x => x.OpenLiveStream(It.IsAny<LiveStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    // MediaSourceManager.OpenLiveStream JSON-clones its internal MediaSourceInfo before returning
                    // it (see Emby.Server.Implementations/Library/MediaSourceManager.cs:693-706); mirror that so
                    // the in-place rewrite below can't be observed on openedSource itself.
                    var clone = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.SerializeToUtf8Bytes(openedSource))!;
                    return new LiveStreamResponse(clone);
                });

            var appHost = new Mock<IServerApplicationHost>();
            appHost.Setup(x => x.GetSmartApiUrl(It.IsAny<HttpRequest>())).Returns("https://media.example.com");

            var helper = CreateHelper(mediaSourceManager: mediaSourceManager.Object, appHost: appHost.Object);

            var info = await helper.GetPlaybackInfo(new Movie(), null, Mock.Of<HttpRequest>()).ConfigureAwait(true);

            var mediaSource = info.MediaSources[0];
            Assert.True(mediaSource.RequiresOpening);
            var preOpenPath = mediaSource.Path;

            var openStreamResult = await helper.OpenMediaSource(
                new DefaultHttpContext(),
                new LiveStreamRequest { OpenToken = mediaSource.OpenToken, ItemId = itemId }).ConfigureAwait(true);

            // MediaInfoController.cs:245 - info.MediaSources = new[] { openStreamResult.MediaSource };
            info.MediaSources = new[] { openStreamResult.MediaSource };

            Assert.Equal("https://media.example.com" + LiveStreamFilesPath, info.MediaSources[0].Path);
            Assert.NotEqual(preOpenPath, info.MediaSources[0].Path);

            // The pristine OpenLiveStream response object must remain unrewritten; only the merged clone changed.
            Assert.Equal("http://172.19.0.3:8096" + LiveStreamFilesPath, openedSource.Path);
        }

        [Theory]
        [InlineData(
            "https://media.example.com",
            "http://172.19.0.3:8096" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "",
            "https://media.example.com" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com/",
            "http://172.19.0.3:8096" + LiveStreamFilesPath + "?token=1",
            MediaProtocol.Http,
            "",
            "https://media.example.com" + LiveStreamFilesPath + "?token=1")]
        [InlineData(
            "https://media.example.com",
            "http://172.19.0.3:8096" + LiveStreamFilesPath + "#fragment",
            MediaProtocol.Http,
            "",
            "https://media.example.com" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com",
            "https://172.19.0.3:8920" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "",
            "https://media.example.com" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com",
            "http://192.168.1.10:8096" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "",
            "https://media.example.com" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com:8920",
            "http://172.19.0.3:8096" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "",
            "https://media.example.com:8920" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com",
            "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "/jellyfin",
            "https://media.example.com/jellyfin" + LiveStreamFilesPath)]
        [InlineData(
            "https://jellyfin",
            "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "/jellyfin",
            "https://jellyfin/jellyfin" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com/jellyfin",
            "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "/jellyfin",
            "https://media.example.com/jellyfin" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com/jellyfin/",
            "http://172.19.0.3:8096/jellyfin" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "/jellyfin",
            "https://media.example.com/jellyfin" + LiveStreamFilesPath)]
        [InlineData(
            "https://media.example.com",
            "http://172.19.0.3:8096/jellyfin2" + LiveStreamFilesPath,
            MediaProtocol.Http,
            "/jellyfin",
            null)]
        [InlineData(
            "https://media.example.com",
            "/media/livetv/buffer/abc/stream.ts",
            MediaProtocol.File,
            "",
            null)]
        [InlineData(
            "https://media.example.com",
            "not a uri",
            MediaProtocol.Http,
            "",
            null)]
        public void GetPublishedLiveStreamPath_VariousInputs_ReturnsExpected(string smartApiUrl, string localPath, MediaProtocol protocol, string baseUrl, string? expected)
        {
            var result = MediaInfoHelper.GetPublishedLiveStreamPath(smartApiUrl, localPath, protocol, baseUrl);

            Assert.Equal(expected, result);
        }

        private static MediaInfoHelper CreateOpenMediaSourceHelper(MediaSourceInfo mediaSource, string smartApiUrl, string baseUrl = "")
        {
            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.OpenLiveStream(It.IsAny<LiveStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new LiveStreamResponse(mediaSource));

            var appHost = new Mock<IServerApplicationHost>();
            appHost.Setup(x => x.GetSmartApiUrl(It.IsAny<HttpRequest>())).Returns(smartApiUrl);

            return CreateHelper(mediaSourceManager: mediaSourceManager.Object, appHost: appHost.Object, baseUrl: baseUrl);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Transcoding policy tests.
        //
        // Strategy: end-to-end through the two public helpers MediaInfoController.GetPostedPlaybackInfo drives,
        // namely GetPlaybackInfo followed by SetDeviceSpecificData for every returned source
        // (see MediaInfoController.cs:177-217). SetDeviceSpecificData constructs the real StreamBuilder over the
        // IMediaEncoder mock, so the real playback determination runs against a realistic device profile and the
        // assertions land on the exact MediaSourceInfo the API serializes back. No production seam had to be
        // invented for these tests.
        //
        // The profile is built so the source cannot be direct played (its container is absent from the direct play
        // profile) and must instead be remuxed into the HLS transcode container, which is the situation the reported
        // bug produces.
        //
        // The user policy is expressed the way production expresses it: a User entity whose Permissions carry
        // EnableAudioPlaybackTranscoding / EnableVideoPlaybackTranscoding / EnablePlaybackRemuxing.
        // ---------------------------------------------------------------------------------------------------------

        private static User CreateUserWithTranscodingPermissions(bool audioTranscoding, bool videoTranscoding, bool remuxing)
        {
            var user = new User("policytest", "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
            user.AddDefaultPermissions();
            user.AddDefaultPreferences();
            user.SetPermission(PermissionKind.EnableAudioPlaybackTranscoding, audioTranscoding);
            user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, videoTranscoding);
            user.SetPermission(PermissionKind.EnablePlaybackRemuxing, remuxing);
            return user;
        }

        private static DeviceProfile CreateHlsCapableVideoProfile()
        {
            return new DeviceProfile
            {
                Id = Guid.NewGuid(),
                Name = "Policy test profile",
                MaxStreamingBitrate = 120_000_000,
                DirectPlayProfiles =
                [
                    // Deliberately does not list the source container, so the source cannot be direct played and the
                    // server falls back to remuxing it into the HLS transcode container. That is exactly the shape of
                    // the reported production failure: the client gets a stream it must start through HLS.
                    new DirectPlayProfile { Type = DlnaProfileType.Video, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac" }
                ],
                TranscodingProfiles =
                [
                    new TranscodingProfile
                    {
                        Type = DlnaProfileType.Video,
                        Container = "ts",
                        VideoCodec = "h264",
                        AudioCodec = "aac",
                        Protocol = MediaStreamProtocol.hls,
                        Context = EncodingContext.Streaming
                    }
                ],
                CodecProfiles = [],
                ContainerProfiles = [],
                SubtitleProfiles = []
            };
        }

        private static MediaSourceInfo CreateVideoSource(Guid itemId)
        {
            return new MediaSourceInfo
            {
                Id = itemId.ToString("N", CultureInfo.InvariantCulture),
                Name = "Policy test source",
                Protocol = MediaProtocol.File,
                Path = "/media/movies/policy-test.mkv",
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
                        Codec = "h264",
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
                new Claim(InternalClaimTypes.DeviceId, Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)),
                new Claim(InternalClaimTypes.Token, "policy-test-token")
            };

            return new ClaimsPrincipal(new ClaimsIdentity(claims));
        }

        /// <summary>
        /// Runs the same two helper calls MediaInfoController.GetPostedPlaybackInfo performs and returns the single
        /// media source the API would serialize back to the client.
        /// </summary>
        private static async Task<MediaSourceInfo> GetControllerPlaybackInfoSource(User user)
        {
            var itemId = Guid.NewGuid();
            var item = new Movie { Id = itemId };
            var mediaSource = CreateVideoSource(itemId);
            var profile = CreateHlsCapableVideoProfile();

            var mediaSourceManager = new Mock<IMediaSourceManager>();
            mediaSourceManager
                .Setup(x => x.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), true, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new[] { mediaSource });

            var userManager = new Mock<IUserManager>();
            userManager.Setup(x => x.GetUserById(It.IsAny<Guid>())).Returns(user);

            var helper = new MediaInfoHelper(
                userManager.Object,
                Mock.Of<ILibraryManager>(),
                mediaSourceManager.Object,
                Mock.Of<IMediaEncoder>(),
                CreateServerConfigurationManager(),
                Mock.Of<ILogger<MediaInfoHelper>>(),
                Mock.Of<INetworkManager>(),
                Mock.Of<IDeviceManager>(),
                Mock.Of<IServerApplicationHost>());

            var info = await helper.GetPlaybackInfo(item, user, Mock.Of<HttpRequest>()).ConfigureAwait(true);

            foreach (var source in info.MediaSources)
            {
                helper.SetDeviceSpecificData(
                    item,
                    source,
                    profile,
                    CreateClaimsPrincipal(user),
                    profile.MaxStreamingBitrate,
                    0,
                    string.Empty,
                    null,
                    null,
                    null,
                    info.PlaySessionId!,
                    user.Id,
                    enableDirectPlay: true,
                    enableDirectStream: true,
                    enableTranscoding: true,
                    allowVideoStreamCopy: true,
                    allowAudioStreamCopy: true,
                    alwaysBurnInSubtitleWhenTranscoding: false,
                    new IPAddress(168_191_001));
            }

            return Assert.Single(info.MediaSources);
        }

        private static IServerConfigurationManager CreateServerConfigurationManager()
        {
            var serverConfigurationManager = new Mock<IServerConfigurationManager>();
            serverConfigurationManager
                .Setup(x => x.GetConfiguration(It.IsAny<string>()))
                .Returns(new NetworkConfiguration());
            serverConfigurationManager
                .SetupGet(x => x.Configuration)
                .Returns(new ServerConfiguration());

            return serverConfigurationManager.Object;
        }

        [Theory]
        [InlineData(false, false, true)] // (a) the reported production case: only remuxing allowed
        [InlineData(false, false, false)] // (d) nothing at all
        public async Task SetDeviceSpecificData_VideoItemWithoutMatchingTranscodePermission_DisablesTranscoding(
            bool audioTranscoding,
            bool videoTranscoding,
            bool remuxing)
        {
            // A video item needs at least one of the video/audio transcoding permissions to be allowed to
            // transcode. EnablePlaybackRemuxing never enables transcoding on its own: remuxing only ever permits a
            // direct stream of the original streams, so SupportsTranscoding must stay false and the response must
            // not advertise a TranscodingUrl the client would happily start playing. TranscodingContainer may still
            // carry the direct-stream container, which is expected and correct: it describes the remux the client is
            // allowed to perform, not an HLS transcode session.
            var user = CreateUserWithTranscodingPermissions(audioTranscoding, videoTranscoding, remuxing);

            var mediaSource = await GetControllerPlaybackInfoSource(user).ConfigureAwait(true);

            Assert.Null(mediaSource.TranscodingUrl);
            Assert.False(mediaSource.SupportsTranscoding);
        }

        [Theory]
        [InlineData(true, false, true)] // (b) audio transcode only
        [InlineData(false, true, true)] // (c) video transcode only
        public async Task SetDeviceSpecificData_VideoItemWithSingleTranscodePermission_KeepsTranscodingEnabled(
            bool audioTranscoding,
            bool videoTranscoding,
            bool remuxing)
        {
            // A video item may legitimately need an audio-only transcode, for example when the client supports the
            // video codec but not the audio track and the video stream is copied. Requiring
            // EnableVideoPlaybackTranscoding alone would drop that supported and wanted path, which is exactly the
            // defect of the previous gate: it only honoured the policy once all three permissions were false.
            var user = CreateUserWithTranscodingPermissions(audioTranscoding, videoTranscoding, remuxing);

            var mediaSource = await GetControllerPlaybackInfoSource(user).ConfigureAwait(true);

            Assert.True(mediaSource.SupportsTranscoding);
            Assert.NotNull(mediaSource.TranscodingUrl);
        }

        [Fact]
        public async Task SetDeviceSpecificData_RemuxingOnlyVideoItem_ExposesNoTranscodeDescriptors()
        {
            // Case (a) in detail: remuxing is allowed but neither audio nor video transcoding is. The remux path may
            // direct stream, but the response must not carry any of the transcode descriptors the client uses to
            // start an HLS playback session. The container descriptor is allowed because the client still
            // direct-streams the remux; only the HLS transcode session must not be advertised.
            var user = CreateUserWithTranscodingPermissions(audioTranscoding: false, videoTranscoding: false, remuxing: true);

            var mediaSource = await GetControllerPlaybackInfoSource(user).ConfigureAwait(true);

            Assert.Null(mediaSource.TranscodingUrl);
            Assert.False(mediaSource.SupportsTranscoding);
            Assert.NotEqual(MediaStreamProtocol.hls, mediaSource.TranscodingSubProtocol);
        }

        [Fact]
        public async Task SetDeviceSpecificData_AllTranscodingPermissionsGranted_KeepsTranscodingEnabled()
        {
            // No-regression guard: with every playback permission granted the user must still be offered transcoding.
            var user = CreateUserWithTranscodingPermissions(audioTranscoding: true, videoTranscoding: true, remuxing: true);

            var mediaSource = await GetControllerPlaybackInfoSource(user).ConfigureAwait(true);

            Assert.True(mediaSource.SupportsTranscoding);
        }
    }
}
