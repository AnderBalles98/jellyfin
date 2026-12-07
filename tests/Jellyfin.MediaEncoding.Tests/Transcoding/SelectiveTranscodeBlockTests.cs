using System;
using MediaBrowser.Controller.MediaEncoding;
using Xunit;

namespace Jellyfin.MediaEncoding.Tests.Transcoding;

/// <summary>
/// Tests for <see cref="TranscodeBlockedMessage.Build"/>, the user-facing message
/// shown when a user may not transcode video and the requested stream cannot be delivered as a
/// stream copy.
/// </summary>
public class SelectiveTranscodeBlockTests
{
    [Fact]
    public void ReturnsNull_WhenOutputIsStreamCopy()
    {
        // A "copy" output means the stream is compatible with the client (legitimate remux).
        Assert.Null(TranscodeBlockedMessage.Build("copy", "hevc"));
        Assert.Null(TranscodeBlockedMessage.Build("COPY", "av1"));
    }

    [Fact]
    public void ReturnsNull_WhenNoVideoCodec()
    {
        // Nothing was selected for re-encoding, so there is nothing to block.
        Assert.Null(TranscodeBlockedMessage.Build(null, "hevc"));
        Assert.Null(TranscodeBlockedMessage.Build(string.Empty, "hevc"));
        Assert.Null(TranscodeBlockedMessage.Build("   ", "hevc"));
    }

    [Fact]
    public void ReturnsMessage_WhenReEncodeRequired()
    {
        // The client would receive an AV1 transcode of HEVC media, which requires video transcoding.
        var message = TranscodeBlockedMessage.Build("av1", "hevc");

        Assert.NotNull(message);
        Assert.Contains("HEVC", message, StringComparison.Ordinal);
        Assert.Contains("transcoding", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Message_MentionsCodec_ForHevc()
    {
        // The message names the original codec of the media, not the transcode target.
        var message = TranscodeBlockedMessage.Build("av1", "h265");

        Assert.NotNull(message);
        Assert.Contains("HEVC", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_MentionsCodec_ForAv1()
    {
        var message = TranscodeBlockedMessage.Build("h264", "av1");

        Assert.NotNull(message);
        Assert.Contains("AV1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_MentionsCodec_ForH264()
    {
        var message = TranscodeBlockedMessage.Build("hevc", "h264");

        Assert.NotNull(message);
        Assert.Contains("H.264", message, StringComparison.Ordinal);
    }
}
