using Jellyfin.Api.Helpers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers;

/// <summary>
/// Regression guard for the legacy (pre shared-transcode-job) behaviour: with the
/// EnableSharedTranscodeJob feature flag off (the default an existing server keeps after an
/// update), the share key must stay salted with deviceId and playSessionId so every client keeps
/// its own transcode job, exactly as before the flag was introduced.
/// </summary>
/// <remarks>
/// The flag-on contrast tests here pin that the new code only changes behaviour when the flag is
/// explicitly enabled. StreamingHelpers.ComputeShareKey is internal and Jellyfin.Api grants
/// InternalsVisibleTo("Jellyfin.Api.Tests"), so it is invoked directly.
/// The subtitle resync flag's legacy behaviour lives in
/// tests/Jellyfin.Server.Implementations.Tests/SyncPlay/LegacySubtitleResyncTests.cs, because only
/// that project references Emby.Server.Implementations.
/// </remarks>
public class LegacyTranscodeBehaviourTests
{
    [Fact]
    public void LegacyDefault_DifferentDevices_ProduceDifferentShareKeys()
    {
        // Two clients asking for the same stream, flag off: the legacy per-client salt must keep
        // them on separate keys, so no client steals another client's transcode job.
        var deviceA = CreateStreamState();
        var deviceB = CreateStreamState();
        deviceB.BaseRequest.DeviceId = "deviceB";
        deviceB.Request.PlaySessionId = "playSessionB";

        Assert.NotEqual(
            StreamingHelpers.ComputeShareKey(deviceA, ".m3u8", sharedJobsEnabled: false, deviceA.BaseRequest.DeviceId, deviceA.Request.PlaySessionId),
            StreamingHelpers.ComputeShareKey(deviceB, ".m3u8", sharedJobsEnabled: false, deviceB.BaseRequest.DeviceId, deviceB.Request.PlaySessionId));
    }

    [Fact]
    public void LegacyDefault_SameDevice_ProducesSameShareKey()
    {
        // The same client asking twice (flag off) must land on the same deterministic key, so it
        // reuses its own job instead of spawning a new one.
        var state = CreateStreamState();
        var first = StreamingHelpers.ComputeShareKey(state, ".m3u8", sharedJobsEnabled: false, state.BaseRequest.DeviceId, state.Request.PlaySessionId);
        var second = StreamingHelpers.ComputeShareKey(CreateStreamState(), ".m3u8", sharedJobsEnabled: false, state.BaseRequest.DeviceId, state.Request.PlaySessionId);

        Assert.Equal(first, second);
    }

    [Fact]
    public void LegacyDefault_KeyDependsOnDeviceId()
    {
        // Only the deviceId changes (flag off): the key must change, matching the legacy
        // one-job-per-device behaviour.
        var withDeviceA = CreateStreamState();
        var withDeviceB = CreateStreamState();
        withDeviceB.BaseRequest.DeviceId = "deviceB";

        Assert.NotEqual(
            StreamingHelpers.ComputeShareKey(withDeviceA, ".m3u8", sharedJobsEnabled: false, withDeviceA.BaseRequest.DeviceId, withDeviceA.Request.PlaySessionId),
            StreamingHelpers.ComputeShareKey(withDeviceB, ".m3u8", sharedJobsEnabled: false, withDeviceB.BaseRequest.DeviceId, withDeviceB.Request.PlaySessionId));
    }

    [Fact]
    public void LegacyDefault_KeyDependsOnPlaySessionId()
    {
        // Only the playSessionId changes (flag off): the key must change, matching the legacy
        // one-job-per-play-session behaviour.
        var sessionA = CreateStreamState();
        var sessionB = CreateStreamState();
        sessionB.Request.PlaySessionId = "playSessionB";

        Assert.NotEqual(
            StreamingHelpers.ComputeShareKey(sessionA, ".m3u8", sharedJobsEnabled: false, sessionA.BaseRequest.DeviceId, sessionA.Request.PlaySessionId),
            StreamingHelpers.ComputeShareKey(sessionB, ".m3u8", sharedJobsEnabled: false, sessionB.BaseRequest.DeviceId, sessionB.Request.PlaySessionId));
    }

    [Fact]
    public void SharedMode_KeyIgnoresDeviceAndPlaySession()
    {
        // Control contrast: with the flag on the client salts drop out of the key, so changing both
        // ids does not change it and the two clients share one job.
        var deviceA = CreateStreamState();
        var deviceB = CreateStreamState();
        deviceB.BaseRequest.DeviceId = "deviceB";
        deviceB.Request.PlaySessionId = "playSessionB";

        Assert.Equal(
            StreamingHelpers.ComputeShareKey(deviceA, ".m3u8", sharedJobsEnabled: true, deviceA.BaseRequest.DeviceId, deviceA.Request.PlaySessionId),
            StreamingHelpers.ComputeShareKey(deviceB, ".m3u8", sharedJobsEnabled: true, deviceB.BaseRequest.DeviceId, deviceB.Request.PlaySessionId));
    }

    [Fact]
    public void SharedMode_KeyStillDependsOnStreamSelection()
    {
        // Decision D1=C: even with the flag on, the selected audio stream shapes the transcode
        // output, so a different audio index must still produce a different key.
        var audio0 = CreateStreamState(audioStreamIndex: 0);
        var audio1 = CreateStreamState(audioStreamIndex: 1);

        Assert.NotEqual(
            StreamingHelpers.ComputeShareKey(audio0, ".m3u8", sharedJobsEnabled: true, audio0.BaseRequest.DeviceId, audio0.Request.PlaySessionId),
            StreamingHelpers.ComputeShareKey(audio1, ".m3u8", sharedJobsEnabled: true, audio1.BaseRequest.DeviceId, audio1.Request.PlaySessionId));
    }

    private static StreamState CreateStreamState(int? audioStreamIndex = 0)
    {
        var state = new StreamState(
            new Mock<IMediaSourceManager>().Object,
            MediaBrowser.Controller.MediaEncoding.TranscodingJobType.Hls,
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
            PlaySessionId = "playSessionA",
            AudioStreamIndex = audioStreamIndex,
            SubtitleStreamIndex = null,
            MaxWidth = 1920,
            MaxHeight = 1080
        };

        state.VideoStream = new MediaStream
        {
            Index = 0,
            Type = MediaStreamType.Video,
            Codec = "hevc",
            Width = 1920,
            Height = 1080
        };

        return state;
    }
}
