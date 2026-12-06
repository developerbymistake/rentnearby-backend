using System.Text.Json;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Social.Chat;

// Wire contract of the chat regression pass: new fields are additive, no old property is renamed or removed.
public class ChatContractShapeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static HashSet<string> Keys<T>() where T : new()
        => JsonDocument.Parse(JsonSerializer.Serialize(new T(), Web)).RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();

    [Fact]
    public void Message_page_keeps_old_fields_and_adds_the_new_ones()
    {
        var k = Keys<ChatMessagesPageDto>();
        Assert.Superset(new HashSet<string> { "items", "lastSeq", "peerLastReadSeq" }, k);
        Assert.Superset(new HashSet<string> { "hasMore", "firstLiveSeq", "serverNow" }, k);
    }

    [Fact]
    public void Room_and_trip_keep_old_fields_and_add_lockReason_and_chatOpenUntil()
    {
        var room = Keys<ChatRoomDto>();
        Assert.Superset(new HashSet<string> { "roomId", "kind", "status", "iStarted", "peer", "trip", "subtitle", "peerIsFriend", "muted",
            "lastSeq", "lastReadSeq", "peerLastReadSeq", "unread", "lastMessageAt", "preview", "canSend", "lock", "freeText", "lockReason" }, room);
        var trip = Keys<RoomTripDto>();
        Assert.Superset(new HashSet<string> { "tripId", "title", "memberCount", "cityKey", "photoUrls", "memberInitials", "isOwner", "ownerName",
            "onlyOwnerSends", "outingKind", "readOnly", "chatOpenUntil" }, trip);
    }

    [Fact]
    public void Message_keeps_old_fields_including_senderId()
        => Assert.Superset(new HashSet<string> { "seq", "senderId", "senderName", "text", "masked", "system", "createdAt", "expiresAt", "clientMessageId" }, Keys<ChatMessageDto>());

    [Fact]
    public void New_dtos_have_the_agreed_camelCase_names()
    {
        Assert.Equal(new HashSet<string> { "ok", "seq", "throttled", "retryAfterMs" }, Keys<DmReadResultDto>());
        Assert.Equal(new HashSet<string> { "serverNow", "cursor", "hasMore", "heads" }, Keys<ChatSyncDto>());
        Assert.Equal(new HashSet<string> { "roomId", "lastSeq", "unread", "status", "lock", "lockReason", "lastMessageAt" }, Keys<SyncRoomHeadDto>());
        Assert.Equal(new HashSet<string> { "events" }, Keys<ChatTelemetryBatchDto>());
        Assert.Equal(new HashSet<string> { "name", "value", "tags", "clientMessageId" }, Keys<ChatTelemetryEventDto>());
    }

    [Fact]
    public void New_fields_read_from_an_old_server_answer_with_defaults()
    {
        var page = JsonSerializer.Deserialize<ChatMessagesPageDto>("""{"items":[],"lastSeq":3}""", Web)!;
        Assert.Null(page.HasMore);
        Assert.Null(page.FirstLiveSeq);
        Assert.Null(page.ServerNow);
        var room = JsonSerializer.Deserialize<ChatRoomDto>("""{"roomId":"00000000-0000-0000-0000-000000000001"}""", Web)!;
        Assert.Null(room.LockReason);
    }

    [Fact]
    public void New_hub_event_names_are_unique_and_do_not_collide()
    {
        var all = typeof(SocialHubEventNames).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Contains("DmSelfRead", all);
        Assert.Contains("DmResync", all);
        Assert.Contains("DmRoomRefresh", all);
        Assert.Equal(["DmMessage", "DmRead", "DmRoomChanged", "DmUnread", "DmRoomSettings", "SessionEnded"], all.Take(6));
    }

    [Fact]
    public void Preview_name_is_the_first_name_and_never_empty()
    {
        Assert.Equal("Aman", SocialRules.PreviewName("Aman Kumar"));
        Assert.Equal("Someone", SocialRules.PreviewName(null));
    }
}
