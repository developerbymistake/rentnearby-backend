using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

// T6: every chat wire shape the app parses is serialised from the real server code and compared with a committed sample
// (ContractSamples/Chat). The app tests parse the same files, so a server field change breaks an app test.
public class ChatWireSamplesTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid Room = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Sender = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Receiver = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Cid = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Trip = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static string SamplesDir
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            {
                var path = Path.Combine(d.FullName, "ContractSamples", "Chat");
                if (Directory.Exists(path)) return path;
            }
            throw new DirectoryNotFoundException("ContractSamples/Chat not found above " + AppContext.BaseDirectory);
        }
    }

    private static ChatMessageDto Message() => new()
    {
        Seq = 7, SenderId = Sender, SenderName = "Aman", Text = "Hello", Masked = false, System = null,
        CreatedAt = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc), ExpiresAt = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
        ClientMessageId = Cid,
    };

    private static JsonNode Wire(object? value) => JsonNode.Parse(JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), Web))!;

    private static void Matches(string file, object? payload)
    {
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(SamplesDir, file)))!;
        var actual = Wire(payload);
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{file} drifted from the server. Server sends:\n{actual.ToJsonString(new JsonSerializerOptions { WriteIndented = true })}");
    }

    private static HashSet<string> Keys(object value) => Wire(value).AsObject().Select(p => p.Key).ToHashSet();

    [Fact]
    public void DmMessage_matches_the_sample()
    {
        var rows = new[] { Sender, Receiver }.Select(u => new SocialChatService.FanRow { UserId = u, Kind = ChatKinds.Trip, Status = ChatRoomStatuses.Active }).ToList();
        var plan = SocialChatService.PlanFanOut(rows, Sender, Room, Message(), "Aman", withEvents: true);
        Assert.Equal(SocialHubEventNames.DmMessage, plan.Events[0].Event);
        Matches("DmMessage.json", plan.Events[0].Payload);
    }

    [Fact]
    public void DmRead_matches_the_sample()
    {
        var events = SocialChatService.TripReadEvents(Sender, Room, 3, [(Receiver, 7L)]);
        Assert.Equal(SocialHubEventNames.DmRead, events.Single().Event);
        Assert.Equal(Receiver, events.Single().UserId);
        Matches("DmRead.json", events.Single().Payload);
    }

    [Fact]
    public void DmSelfRead_matches_the_sample()
    {
        var e = SocialChatService.SelfReadEvent(Sender, Room, 7, 2);
        Assert.Equal(SocialHubEventNames.DmSelfRead, e.Event);
        Matches("DmSelfRead.json", e.Payload);
    }

    [Fact]
    public void DmRoomChanged_matches_the_sample()
        => Matches("DmRoomChanged.json", TripGroupChat.GonePayload(Room, Trip, ChatLockReasons.Removed));

    [Fact]
    public void DmUnread_of_a_group_room_matches_the_sample_and_a_plain_one_keeps_the_old_shape()
    {
        var counts = new Dictionary<Guid, ChatUnreadDto> { [Receiver] = new() { People = 1, Trips = 2, Requests = 0, Total = 3 } };
        var withRoom = SocialAfterCommit.UnreadEvents([Receiver], [(Room, 9L, new[] { Receiver })], counts).Single();
        Assert.Equal(SocialHubEventNames.DmUnread, withRoom.Event);
        Matches("DmUnread.json", withRoom.Payload);
        var plain = SocialAfterCommit.UnreadEvents([Receiver], [], counts).Single();
        Assert.Equal(new HashSet<string> { "people", "trips", "requests", "official", "total" }, Keys(plain.Payload));
    }

    [Fact]
    public void Messages_page_matches_the_sample_and_parses_back_to_the_same_wire()
    {
        var page = new ChatMessagesPageDto
        {
            Items = [Message()], LastSeq = 7, PeerLastReadSeq = 5, HasMore = false, FirstLiveSeq = 1,
            ServerNow = new DateTime(2026, 12, 6, 10, 0, 5, DateTimeKind.Utc),
        };
        Matches("MessagesPage.json", page);
        var parsed = JsonSerializer.Deserialize<ChatMessagesPageDto>(File.ReadAllText(Path.Combine(SamplesDir, "MessagesPage.json")), Web)!;
        Assert.True(JsonNode.DeepEquals(Wire(page), Wire(parsed)));
    }

    [Fact]
    public void Message_sample_parses_into_the_message_dto()
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(SamplesDir, "DmMessage.json")))!["message"]!.ToJsonString();
        var parsed = JsonSerializer.Deserialize<ChatMessageDto>(node, Web)!;
        Assert.Equal((7L, Sender, Cid), (parsed.Seq, parsed.SenderId, parsed.ClientMessageId));
    }

    [Fact]
    public void Room_refresh_send_ack_sync_and_hub_ack_keep_their_keys()
    {
        Assert.Equal(new HashSet<string> { "roomId", "tripId" }, Keys(TripGroupChat.RefreshPayload(Room, Trip)));
        Assert.Equal(new HashSet<string> { "ok", "message", "type", "data" }, Keys(new DmSendResultDto { Ok = true, Message = Message() }));
        Assert.Equal(new HashSet<string> { "ok", "seq", "throttled", "retryAfterMs" }, Keys(new DmReadResultDto { Ok = true, Seq = 7 }));
        Assert.Equal(new HashSet<string> { "serverNow", "cursor", "hasMore", "heads" }, Keys(new ChatSyncDto()));
        Assert.Equal(new HashSet<string> { "roomId", "lastSeq", "unread", "status", "lock", "lockReason", "lastMessageAt" }, Keys(new SyncRoomHeadDto()));
    }

    [Fact]
    public async Task DmResync_carries_reason_and_retryAfterMs()
    {
        var hub = new FakeHubContext();
        var sub = hub.Subscribe("c1", "g1");
        var sender = new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance);
        Assert.True(await sender.SendResyncAsync(["g1"], DmResyncReasons.Overflow, 0));
        var got = sub.Snapshot().Single();
        Assert.Equal(SocialHubEventNames.DmResync, got.Event);
        var node = Wire(got.Arg).AsObject();
        Assert.Equal(DmResyncReasons.Overflow, (string?)node["reason"]);
        Assert.Equal(0, (int?)node["retryAfterMs"]);
    }

    [Fact]
    public async Task One_clientMessageId_costs_one_send_permit_over_hub_then_rest()
    {
        var limiter = new InMemoryRateLimitService();
        var limit = SocialRateLimits.ChatSend(Sender);
        var (hubPermit, hubDenied) = await SocialSendGuard.TakePermitAsync(limiter, limit, Sender, Cid);
        Assert.Null(hubDenied);
        Assert.False(hubPermit!.Replay);
        var (restPermit, restDenied) = await SocialSendGuard.TakePermitAsync(limiter, limit, Sender, Cid);
        Assert.Null(restDenied);
        Assert.True(restPermit!.Replay);
        // 29 more fresh ids still fit: the replay did not spend a second permit of the 30 a minute.
        for (var i = 0; i < 29; i++)
            Assert.NotNull((await SocialSendGuard.TakePermitAsync(limiter, limit, Sender, Guid.NewGuid())).Permit);
        Assert.NotNull((await SocialSendGuard.TakePermitAsync(limiter, limit, Sender, Guid.NewGuid())).Refusal);
    }
}
