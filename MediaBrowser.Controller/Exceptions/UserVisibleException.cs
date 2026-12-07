using System;

namespace MediaBrowser.Controller.Exceptions;

/// <summary>
/// Exception whose message is safe to surface to the client. Use it for actionable configuration
/// problems (for example a missing encoder) that the caller can resolve, and never for conditions
/// that could leak internal state.
/// </summary>
/// <remarks>
/// Lives in MediaBrowser.Controller because both Jellyfin.Api (which decides whether to expose the
/// message) and MediaBrowser.MediaEncoding (which throws it) reference this layer; referencing
/// Jellyfin.Api from MediaBrowser.MediaEncoding would invert the dependency graph.
/// </remarks>
public class UserVisibleException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UserVisibleException"/> class.
    /// </summary>
    /// <param name="message">The message that describes the error. Safe to show to the client.</param>
    public UserVisibleException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UserVisibleException"/> class.
    /// </summary>
    /// <param name="message">The message that describes the error. Safe to show to the client.</param>
    /// <param name="innerException">The exception that is the cause of this exception.</param>
    public UserVisibleException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}