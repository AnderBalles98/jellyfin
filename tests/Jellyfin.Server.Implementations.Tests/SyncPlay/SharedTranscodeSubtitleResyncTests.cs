using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay.Requests;
using MediaBrowser.Model.SyncPlay;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using SyncPlayGroup = Emby.Server.Implementations.SyncPlay.Group;

namespace Jellyfin.Server.Implementations.Tests.SyncPlay;

/// <summary>
/// Phase 1 (TDD RED) contract tests for the subtitle resync side of the shared transcode job.
/// </summary>
/// <remarks>
/// These live next to <see cref="SyncPlayManagerTests"/> because only this project references
/// Emby.Server.Implementations, where SyncPlay's Group lives. The shared transcode job half of the
/// contract is in tests/Jellyfin.Api.Tests/Helpers/SharedTranscodeJobTests.cs.
/// Every test here is expected to FAIL today; the failures specify what Phase 2 has to add.
/// </remarks>
public class SharedTranscodeSubtitleResyncTests
{
    [Fact]
    public void GroupPosition_IsExposedAsReference()
    {
        var harness = new SyncPlayGroupHarness();
        var referenceTicks = TimeSpan.FromMinutes(10).Ticks;
        // No SetPlayingItem call here: switching the playing item restarts the position at 0, so
        // SetPlayQueue (which sets PositionTicks = startPositionTicks) must be the last position write.
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, referenceTicks);

        // The group position is the reference every member resyncs its subtitles against, so a member
        // has to be able to observe it. The tolerated drift window that bounds that reference is
        // internal today, which is why the assertion targets the command payload instead.
        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);
        Assert.Equal(referenceTicks, command.PositionTicks);
    }

    [Fact]
    public void SubtitleResyncPayload_DoesNotCarryAbsoluteOffset()
    {
        // SendCommand must never push an absolute subtitle offset over the offset the user chose
        // manually on the client, so a resync payload has to stay relative.
        var relativeField = typeof(SendCommand).GetProperty(
            "RelativeSubtitleOffsetTicks",
            BindingFlags.Instance | BindingFlags.Public);

        Assert.NotNull(relativeField);
    }

    [Fact]
    public void SubtitleResync_RespectsLimit()
    {
        // A member whose subtitle drifted 5 minutes off the group reference must not be moved by the
        // full 5 minutes: the correction has to stay inside the tolerated drift window.
        var harness = new SyncPlayGroupHarness();

        var fiveMinutesInTicks = TimeSpan.FromMinutes(5).Ticks;
        var clampedPositive = harness.Group.ClampSubtitleResyncTicks(fiveMinutesInTicks);
        var clampedNegative = harness.Group.ClampSubtitleResyncTicks(-fiveMinutesInTicks);

        Assert.Equal(harness.Group.MaxSubtitleResyncTicks, clampedPositive);
        Assert.Equal(-harness.Group.MaxSubtitleResyncTicks, clampedNegative);

        // A drift inside the window is passed through untouched.
        var smallDrift = TimeSpan.FromMilliseconds(100).Ticks;
        Assert.Equal(smallDrift, harness.Group.ClampSubtitleResyncTicks(smallDrift));
    }

    [Fact]
    public void SubtitleResync_FlagDisabled_DoesNotPublishOffset()
    {
        // While the EnableSubtitleResync feature flag is off (the default) the server must not
        // publish any subtitle resync correction, so the command payload stays null.
        var harness = new SyncPlayGroupHarness();
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, TimeSpan.FromMinutes(10).Ticks);

        Assert.False(harness.Group.EnableSubtitleResync);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);
        Assert.Null(command.RelativeSubtitleOffsetTicks);
    }

    [Fact]
    public void SubtitleResync_FlagEnabled_PublishesClampedRelativeOffset()
    {
        // With the flag on, every SyncPlay command carries a relative correction that stays inside
        // the tolerated drift window: it is never null and never exceeds MaxSubtitleResyncTicks.
        var harness = new SyncPlayGroupHarness();
        harness.Group.EnableSubtitleResync = true;
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, TimeSpan.FromMinutes(10).Ticks);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);

        Assert.NotNull(command.RelativeSubtitleOffsetTicks);
        Assert.InRange(
            command.RelativeSubtitleOffsetTicks!.Value,
            -harness.Group.MaxSubtitleResyncTicks,
            harness.Group.MaxSubtitleResyncTicks);
    }

    [Fact]
    public void SubtitleResync_ComputesDriftFromMemberPosition()
    {
        // With the flag on, the command has to carry the real drift measured against the group
        // reference, not a constant zero: a member reporting a position offset by one tolerated
        // drift window must receive exactly that (relative) correction.
        var harness = new SyncPlayGroupHarness();
        harness.Group.EnableSubtitleResync = true;

        var referenceTicks = TimeSpan.FromMinutes(10).Ticks;
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, referenceTicks);

        // SetPlayQueue is the last position write (SetPlayingItem would restart the position at 0).
        // The member reports a position inside the tolerated drift window around the reference, so
        // the correction is not clamped and the test asserts the exact measured drift.
        var expectedDrift = harness.Group.MaxSubtitleResyncTicks;
        var member = harness.CreateSession("session-2", referenceTicks + expectedDrift);
        harness.Group.SessionJoin(member, new JoinGroupRequest(harness.Group.GroupId), CancellationToken.None);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);

        Assert.NotNull(command.RelativeSubtitleOffsetTicks);
        Assert.NotEqual(0, command.RelativeSubtitleOffsetTicks!.Value);
        Assert.Equal(expectedDrift, command.RelativeSubtitleOffsetTicks!.Value);
    }

    [Fact]
    public void SubtitleResync_DriftIsClamped()
    {
        // A member 5 minutes off the group reference must not be moved by the full 5 minutes: the
        // measured drift has to come out clamped to the tolerated drift window.
        var harness = new SyncPlayGroupHarness();
        harness.Group.EnableSubtitleResync = true;

        var referenceTicks = TimeSpan.FromMinutes(10).Ticks;
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, referenceTicks);

        var member = harness.CreateSession(
            "session-2",
            referenceTicks + TimeSpan.FromMinutes(5).Ticks);
        harness.Group.SessionJoin(member, new JoinGroupRequest(harness.Group.GroupId), CancellationToken.None);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);

        Assert.NotNull(command.RelativeSubtitleOffsetTicks);
        Assert.Equal(harness.Group.MaxSubtitleResyncTicks, command.RelativeSubtitleOffsetTicks!.Value);
    }

    [Fact]
    public void SubtitleResync_SessionWithoutPosition_PublishesZero()
    {
        // A member that has not reported a position (PlayState.PositionTicks is null, fed by
        // POST /Sessions/Playing/Progress) gives no measurement, so the published correction is 0.
        var harness = new SyncPlayGroupHarness();
        harness.Group.EnableSubtitleResync = true;

        var referenceTicks = TimeSpan.FromMinutes(10).Ticks;
        harness.Group.SetPlayQueue(new[] { harness.PlaylistItemId }, 0, referenceTicks);

        var member = harness.CreateSession("session-2", positionTicks: null);
        harness.Group.SessionJoin(member, new JoinGroupRequest(harness.Group.GroupId), CancellationToken.None);

        var command = harness.Group.NewSyncPlayCommand(SendCommandType.Seek);

        Assert.NotNull(command.RelativeSubtitleOffsetTicks);
        Assert.Equal(0, command.RelativeSubtitleOffsetTicks!.Value);
    }

    private sealed class SyncPlayGroupHarness
    {
        public SyncPlayGroupHarness()
        {
            PlaylistItemId = Guid.NewGuid();

            // SetPlayQueue and SetPlayingItem both resolve the item through the library manager to
            // pick up its runtime, so the stub has to answer for the playlist item id.
            var libraryManager = new Mock<ILibraryManager>();
            var item = new Mock<BaseItem>();
            item.Object.RunTimeTicks = TimeSpan.FromMinutes(30).Ticks;
            item.Setup(i => i.IsVisibleStandalone(It.IsAny<User>())).Returns(true);
            libraryManager.Setup(m => m.GetItemById(PlaylistItemId)).Returns(item.Object);

            var userManager = new Mock<IUserManager>();
            var user = new User("tester", "auth-provider", "pwdreset-provider");
            userManager.Setup(m => m.GetUserById(It.IsAny<Guid>())).Returns(user);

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

            SessionManager = sessionManager;

            Group = new SyncPlayGroup(
                NullLoggerFactory.Instance,
                userManager.Object,
                sessionManager.Object,
                libraryManager.Object);
        }

        public SyncPlayGroup Group { get; }

        public Guid PlaylistItemId { get; }

        private Mock<ISessionManager> SessionManager { get; }

        /// <summary>
        /// Creates a session whose PlayState already carries a reported position, mimicking a
        /// member that has been feeding POST /Sessions/Playing/Progress.
        /// </summary>
        public SessionInfo CreateSession(string id, long? positionTicks)
        {
            var session = new SessionInfo(SessionManager.Object, NullLogger.Instance)
            {
                Id = id,
                UserName = id
            };
            session.PlayState.PositionTicks = positionTicks;
            return session;
        }
    }
}
