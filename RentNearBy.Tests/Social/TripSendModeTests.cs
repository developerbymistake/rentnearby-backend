using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social;

// I-39 (owner 2026-11-28): the trip owner picks who can send in the trip chat, Everyone or Only me. Members keep reading.
public class TripSendModeTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Member = Guid.NewGuid();

    private static SocialChatService.RoomRow Row(bool onlyOwner, int sentCount = 0) => new()
    {
        RoomId = Guid.NewGuid(), Kind = ChatKinds.Trip, Status = ChatRoomStatuses.Active, TripId = Guid.NewGuid(), LastSeq = 4,
        SentCount = sentCount, OnlyOwnerSends = onlyOwner, TripOwnerId = Owner, TripOwnerName = "Rahul Verma", TripTitle = "Manali",
    };

    [Fact]
    public void Left_beats_owner_only_and_owner_only_beats_plus()
    {
        Assert.Equal(ChatLocks.Left, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, true, false, groupChat: false, ownerOnly: true));
        Assert.Equal(ChatLocks.OwnerOnly, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, false, false, groupChat: false, sentCount: 1, ownerOnly: true));
        Assert.Equal(ChatLocks.OwnerOnly, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, false, true, groupChat: true, ownerOnly: true));
        // Off = today's results.
        Assert.Equal(ChatLocks.Plus, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, false, false, groupChat: false, sentCount: 1));
        Assert.Equal(ChatLocks.None, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, false, false, groupChat: true, sentCount: 9));
    }

    [Fact]
    public void The_owner_sends_and_a_member_reads_only_while_only_me_is_on()
    {
        var owner = SocialChatService.ToRoom(Row(true), Owner, isPlus: true, groupChat: true);
        Assert.Equal((ChatLocks.None, true), (owner.Lock, owner.CanSend));
        Assert.Equal((true, "Rahul", true), (owner.Trip!.IsOwner, owner.Trip.OwnerName, owner.Trip.OnlyOwnerSends));

        var member = SocialChatService.ToRoom(Row(true), Member, isPlus: true, groupChat: true);
        Assert.Equal((ChatLocks.OwnerOnly, false), (member.Lock, member.CanSend));
        Assert.Equal((false, "Rahul", true), (member.Trip!.IsOwner, member.Trip.OwnerName, member.Trip.OnlyOwnerSends));
    }

    [Fact]
    public void Everyone_mode_keeps_todays_locks()
    {
        var free = SocialChatService.ToRoom(Row(false, sentCount: 1), Member, isPlus: false, groupChat: false);
        Assert.Equal((ChatLocks.Plus, false), (free.Lock, free.CanSend));
        var plus = SocialChatService.ToRoom(Row(false, sentCount: 1), Member, isPlus: true, groupChat: true);
        Assert.Equal((ChatLocks.None, true), (plus.Lock, plus.CanSend));
        Assert.False(plus.Trip!.OnlyOwnerSends);
        // The owner keeps his own Plus rule in both modes.
        var freeOwner = SocialChatService.ToRoom(Row(true, sentCount: 1), Owner, isPlus: false, groupChat: false);
        Assert.Equal(ChatLocks.Plus, freeOwner.Lock);
    }

    [Fact]
    public void A_direct_room_never_gets_the_owner_lock()
    {
        var row = Row(true);
        row.Kind = ChatKinds.Direct;
        row.TripId = null;
        row.RequestedByUserId = Member;
        var dto = SocialChatService.ToRoom(row, Member, isPlus: true, groupChat: true);
        Assert.NotEqual(ChatLocks.OwnerOnly, dto.Lock);
        Assert.Null(dto.Trip);
    }

    [Fact]
    public void The_system_kind_fits_its_column()
    {
        Assert.Equal("sendmode", ChatSystemKinds.SendMode);
        Assert.Contains(ChatSystemKinds.SendMode, ChatSystemKinds.All);
        Assert.Contains("'sendmode'", ChatSystemKinds.SqlList);
        Assert.All(ChatSystemKinds.All, k => Assert.True(k.Length <= 8, k));
        Assert.Equal("ownerOnly", ChatLocks.OwnerOnly);
        Assert.Equal("DmRoomSettings", SocialHubEventNames.DmRoomSettings);
    }

    [Fact]
    public void A_refused_member_send_is_409_and_gives_the_permit_back()
    {
        Assert.Equal(409, SocialErrorTypes.StatusOf(SocialErrorTypes.OnlyOwnerSends));
        Assert.True(SocialRateLimits.ChatSendGivesBack(SocialErrorTypes.OnlyOwnerSends));
        Assert.Contains(SocialErrorTypes.OnlyOwnerSends, SocialErrorTypes.All);
    }

    [Fact]
    public void The_send_and_the_setting_carry_the_owner_guard()
    {
        const string guard = "ot.\"OwnerUserId\" = @me";
        Assert.Contains(guard, SocialChatService.OwnerOnlySql);
        Assert.Contains("r.\"OnlyOwnerSends\"", SocialChatService.OwnerOnlySql);
        Assert.Contains("AND NOT " + SocialChatService.OwnerOnlySql, SocialChatService.BumpSql);
        Assert.Contains(SocialChatService.OwnerOnlySql + " AS \"OwnerOnlyBlocks\"", SocialChatService.StateSql);
        Assert.Contains("t.\"OwnerUserId\" = @me", SocialChatService.SetSql);
        Assert.Contains("r.\"Kind\" = 'T'", SocialChatService.SetSql);
        Assert.Contains("\"OnlyOwnerSends\" <> @on", SocialChatService.SetSql);
        Assert.Contains(SocialChatService.SeekerSql, SocialChatService.SetSql);
        Assert.Contains(SocialChatService.MemberOf("r.\"Id\""), SocialChatService.SetSql);
        Assert.Contains(SocialChatService.MemberOf("r.\"Id\""), SocialChatService.SettingSql);
    }

    [Fact]
    public void Every_room_select_alias_is_a_room_row_property()
    {
        var props = typeof(SocialChatService.RoomRow).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToHashSet();
        var aliases = Regex.Matches(SocialChatService.RoomSelect, "AS \"(\\w+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("TripOwnerId", aliases);
        Assert.Contains("TripOwnerName", aliases);
        Assert.All(aliases, a => Assert.Contains(a, props));
        Assert.Contains("r.\"OnlyOwnerSends\"", SocialChatService.RoomSelect);
        Assert.Contains("LEFT JOIN \"Users\" ou ON ou.\"Id\" = t.\"OwnerUserId\"", SocialChatService.RoomSelect);
    }

    [Fact]
    public void The_room_trip_wire_carries_the_owner_fields()
    {
        var json = JsonSerializer.Serialize(new RoomTripDto { IsOwner = true, OwnerName = "Rahul", OnlyOwnerSends = true },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"isOwner\":true", json);
        Assert.Contains("\"ownerName\":\"Rahul\"", json);
        Assert.Contains("\"onlyOwnerSends\":true", json);
        Assert.False(JsonSerializer.Deserialize<ChatSendModeRequest>("{\"onlyOwnerSends\":false}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.OnlyOwnerSends);
    }
}
