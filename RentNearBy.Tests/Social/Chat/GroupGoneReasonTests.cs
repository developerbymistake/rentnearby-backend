using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Social.Chat;

public class GroupGoneReasonTests
{
    private static string Src(params string[] path) => File.ReadAllText(Path.Combine([OutingModel.Root, .. path]));

    private const string Out = "RentNearBy.Infrastructure/Services/Outings/";

    [Fact]
    public void Block_removal_by_owner_writes_removed_and_a_member_leave_writes_left()
        => Assert.Contains("OnMemberGoneAsync(r.TripId, r.UserId, r.ByOwner ? ChatLockReasons.Removed : ChatLockReasons.Left, ct)",
            Src(Out + "OutingBlockParticipant.cs"));

    [Fact]
    public void Room_read_and_sync_heads_both_derive_the_reason_from_the_data()
    {
        foreach (var sql in new[] { SocialChatService.RoomSelect, SocialChatSync.HeadsSql })
        {
            Assert.Contains("AS \"GoneReason\"", sql);
            Assert.Contains($"'{ChatLockReasons.Removed}'", sql);
            Assert.Contains($"'{ChatLockReasons.Closed}'", sql);
        }
    }

    [Fact]
    public void Removed_closed_and_left_rows_fill_the_reason_on_room_and_head_only_when_locked_left()
    {
        var room = SocialChatService.ToRoom(new SocialChatService.RoomRow
        {
            Kind = ChatKinds.Trip, TripId = Guid.NewGuid(), LeftAt = DateTime.UtcNow, GoneReason = ChatLockReasons.Removed,
        }, Guid.NewGuid(), isPlus: false);
        Assert.Equal(ChatLocks.Left, room.Lock);
        Assert.Equal(ChatLockReasons.Removed, room.LockReason);

        var plain = SocialChatService.ToRoom(new SocialChatService.RoomRow
        {
            Kind = ChatKinds.Trip, TripId = Guid.NewGuid(), LeftAt = DateTime.UtcNow,
        }, Guid.NewGuid(), isPlus: false);
        Assert.Equal(ChatLockReasons.Left, plain.LockReason);

        var live = SocialChatService.ToRoom(new SocialChatService.RoomRow { Kind = ChatKinds.Trip, TripId = Guid.NewGuid() }, Guid.NewGuid(), isPlus: true);
        Assert.Null(live.LockReason);

        var head = SocialChatSync.ToHead(new SocialChatSync.SyncRow
        {
            Kind = ChatKinds.Trip, LeftAt = DateTime.UtcNow, GoneReason = ChatLockReasons.Closed,
        }, Guid.NewGuid(), isPlus: false, groupChat: true, directFree: false, directSpent: false);
        Assert.Equal(ChatLockReasons.Closed, head.LockReason);
    }

    [Fact]
    public void Owner_complete_and_the_sweep_hint_the_rooms_after_the_state_change()
    {
        var svc = Src(Out + "OutingService.cs");
        var complete = svc[svc.IndexOf("CompleteInTxAsync(Guid me", StringComparison.Ordinal)..];
        Assert.True(complete.IndexOf("groupChat.OnOutingChangedAsync(tripId", StringComparison.Ordinal)
            > complete.IndexOf("ExecuteSqlRawAsync(CompleteSql", StringComparison.Ordinal));
        Assert.Contains("if (afterCommit is not null) await afterCommit.FlushAsync(ct);", svc);
        Assert.Contains("HintRoomsAsync(sp, ids, logger)", Src("RentNearBy.Infrastructure/Services/TripTimerService.cs"));
    }

    [Fact]
    public void Edit_delete_and_hide_flush_what_the_group_chat_queued()
    {
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(Src(Out + "OutingService.cs"), @"afterCommit\.FlushAsync").Count);
        Assert.Contains("afterCommit.FlushAsync(ct)", Src(Out + "OutingHideService.cs"));
    }
}
