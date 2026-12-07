using System;
using MediaBrowser.MediaEncoding.Transcoding;
using Xunit;

namespace Jellyfin.MediaEncoding.Tests.Encoder;

public class UnsupportedEncoderTests
{
    [Fact]
    public void ReturnsNull_WhenEncoderIsNull()
    {
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage(null, "av1"));
    }

    [Fact]
    public void ReturnsNull_WhenEncoderIsBlank()
    {
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage(string.Empty, "av1"));
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage("   ", "av1"));
    }

    [Fact]
    public void ReturnsNull_WhenEncoderIsCopy()
    {
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage("copy", "av1"));
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage("copy", null));
    }

    [Fact]
    public void ReturnsMessage_WhenEncoderMissing()
    {
        var message = TranscodeManager.BuildUnsupportedEncoderMessage("libsvtav1", "av1");

        Assert.NotNull(message);
        Assert.Contains("libsvtav1", message, StringComparison.Ordinal);
        Assert.Contains("AV1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_IncludesCodecName_ForHevc()
    {
        var message = TranscodeManager.BuildUnsupportedEncoderMessage("libx265", "hevc");

        Assert.NotNull(message);
        Assert.Contains("libx265", message, StringComparison.Ordinal);
        Assert.Contains("HEVC", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_IncludesCodecName_ForH264()
    {
        var message = TranscodeManager.BuildUnsupportedEncoderMessage("h264_nvenc", "h264");

        Assert.NotNull(message);
        Assert.Contains("h264_nvenc", message, StringComparison.Ordinal);
        Assert.Contains("H.264", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnsNull_WhenOutputVideoCodecIsNull()
    {
        Assert.Null(TranscodeManager.BuildUnsupportedEncoderMessage("libsvtav1", null));
    }
}
