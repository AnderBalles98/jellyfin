using System;
using MediaBrowser.MediaEncoding.Transcoding;
using Xunit;

namespace Jellyfin.MediaEncoding.Tests.Transcoding;

/// <summary>
/// Tests for <see cref="TranscodeManager.BuildTranscodeBlockedMessage"/>, the user-facing message
/// shown when a user may not transcode video and the requested stream cannot be delivered as a
/// stream copy.
/// </summary>
public class SelectiveTranscodeBlockTests
{
    [Fact]
    public void ReturnsNull_WhenOutputIsStreamCopy()
    {
        // A "copy" output means the stream is compatible with the client (legitimate remux).
        Assert.Null(TranscodeManager.BuildTranscodeBlockedMessage("copy", "hevc"));
        Assert.Null(TranscodeManager.BuildTranscodeBlockedMessage("COPY", "av1"));
    }

    [Fact]
    public void ReturnsNull_WhenNoVideoCodec()
    {
        // Nothing was selected for re-encoding, so there is nothing to block.
        Assert.Null(TranscodeManager.BuildTranscodeBlockedMessage(null, "hevc"));
        Assert.Null(TranscodeManager.BuildTranscodeBlockedMessage(string.Empty, "hevc"));
        Assert.Null(TranscodeManager.BuildTranscodeBlockedMessage("   ", "hevc"));
    }

    [Fact]
    public void ReturnsMessage_WhenReEncodeRequired()
    {
        // The client would receive an AV1 transcode of HEVC media, which requires video transcoding.
        var message = TranscodeManager.BuildTranscodeBlockedMessage("av1", "hevc");

        Assert.NotNull(message);
        Assert.Contains("HEVC", message, StringComparison.Ordinal);
        Assert.Contains("transcoding", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Message_MentionsCodec_ForHevc()
    {
        // The message names the original codec of the media, not the transcode target.
        var message = TranscodeManager.BuildTranscodeBlockedMessage("av1", "h265");

        Assert.NotNull(message);
        Assert.Contains("HEVC", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_MentionsCodec_ForAv1()
    {
        var message = TranscodeManager.BuildTranscodeBlockedMessage("h264", "av1");

        Assert.NotNull(message);
        Assert.Contains("AV1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_MentionsCodec_ForH264()
    {
        var message = TranscodeManager.BuildTranscodeBlockedMessage("hevc", "h264");

        Assert.NotNull(message);
        Assert.Contains("H.264", message, StringComparison.Ordinal);
    }
}
