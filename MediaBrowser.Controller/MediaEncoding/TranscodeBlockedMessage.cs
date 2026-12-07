using System;
using System.Globalization;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Builds the user-facing message shown when a user may not transcode video and the requested stream
/// cannot be delivered without re-encoding it, that is when the output video codec is not "copy".
/// </summary>
/// <remarks>
/// Lives in MediaBrowser.Controller because both of its callers sit on top of this layer:
/// MediaBrowser.MediaEncoding throws it from the transcode job, and Jellyfin.Api throws it when the
/// master playlist is requested, so the text cannot drift between the two rejection points.
/// </remarks>
public static class TranscodeBlockedMessage
{
    /// <summary>
    /// Builds the message used when the user may not transcode video and the requested stream cannot
    /// be delivered without re-encoding it, that is when the output video codec is not "copy".
    /// Returns null when nothing needs to be blocked, that is when the output is a stream copy or no
    /// output video codec was selected.
    /// </summary>
    /// <param name="outputVideoCodec">The output video codec selected for the job, e.g. "av1".</param>
    /// <param name="videoCodec">The source video codec of the media, e.g. "hevc".</param>
    /// <returns>The user-facing error message, or null when there is nothing to report.</returns>
    public static string? Build(string? outputVideoCodec, string? videoCodec)
    {
        if (string.IsNullOrWhiteSpace(outputVideoCodec)
            || EncodingHelper.IsCopyCodec(outputVideoCodec))
        {
            return null;
        }

        var codecName = string.IsNullOrWhiteSpace(videoCodec)
            ? "a format that the client does not support"
            : GetFriendlyCodecName(videoCodec);

        return string.Format(
            CultureInfo.InvariantCulture,
            "This media cannot be played on this client: it is {0} and the client does not support that format, while transcoding is disabled for this user. Enable video transcoding for the user, install client support for {0}, or use a client that supports it.",
            codecName);
    }

    /// <summary>
    /// Maps a video codec identifier to the display name used in user-facing messages.
    /// Unknown identifiers are returned unchanged.
    /// </summary>
    /// <param name="codec">The video codec identifier, e.g. "hevc" or "av1".</param>
    /// <returns>The human-readable codec name.</returns>
    private static string GetFriendlyCodecName(string codec) => codec.ToLowerInvariant() switch
    {
        "av1" => "AV1",
        "hevc" or "h265" => "HEVC",
        "h264" => "H.264",
        _ => codec
    };
}
