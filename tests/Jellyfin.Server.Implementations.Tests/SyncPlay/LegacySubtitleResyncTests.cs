using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.SyncPlay;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using SyncPlayGroup = Emby.Server.Implementations.SyncPlay.Group;

namespace Jellyfin.Server.Implementations.Tests.SyncPlay;

/// <summary>
/// Regression guard for the legacy (pre subtitle-resync) SyncPlay behaviour: with the
/// EnableSubtitleResync feature flag off (the default an existing server keeps after an update),
/// NewSyncPlayCommand must publish no subtitle offset at all, so payloads stay byte-for-byte what
/// servers sent before the flag existed.
/// </summary>
/// <remarks>
/// The shared transcode job half of the flag contract lives in
/// tests/Jellyfin.Api.Tests/Helpers/LegacyTranscodeBehaviourTests.cs. The harness below mirrors the
/// minimal SyncPlayGroupHarness in SharedTranscodeSubtitleResyncTests.cs (which is private sealed),
/// duplicated here so that file stays untouched.
/// </remarks>
public class LegacySubtitleResyncTests
{
    [Fact]
    public void LegacyDefault_SubtitleResyncFlagOff_PublishesNoOffset()
    {
        // Flag off is the default: the group must not carry any resync correction, and every
        // command it builds leaves RelativeSubtitleOffsetTicks null (legacy payload).
        var harness = new MinimalSyncPlayGroupHarness();
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, TimeSpan.FromMinutes(10).Ticks);

        Assert.False(harness.Group.EnableSubtitleResync);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);
        Assert.Null(command.RelativeSubtitleOffsetTicks);
    }

    private sealed class MinimalSyncPlayGroupHarness
    {
        public MinimalSyncPlayGroupHarness()
        {
            PlaylistItemId = Guid.NewGuid();

            // SetPlayQueue and SetPlayingItem both resolve the item through the library manager to
            // pick up its runtime, so the stub has to answer for the playlist item id.
            var libraryManager = new Mock<ILibraryManager>();
            var item = new Mock<BaseItem>();
            item.Object.RunTimeTicks = TimeSpan.FromMinutes(30).Ticks;
            libraryManager.Setup(m => m.GetItemById(PlaylistItemId)).Returns(item.Object);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager
                .Setup(m => m.SendSyncPlayCommand(It.IsAny<string>(), It.IsAny<SendCommand>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            sessionManager
                .Setup(m => m.SendSyncPlayGroupUpdate(
                    It.IsAny<string>(),
                    It.IsAny<GroupUpdate<GroupStateUpdate>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            Group = new SyncPlayGroup(
                NullLoggerFactory.Instance,
                new Mock<IUserManager>().Object,
                sessionManager.Object,
                libraryManager.Object);
        }

        public SyncPlayGroup Group { get; }

        public Guid PlaylistItemId { get; }
    }
}
