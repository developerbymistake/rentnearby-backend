using RentNearBy.Api.Handlers;

namespace RentNearBy.Tests.Notifications;

public class ChatPushDataTests
{
    private static readonly Guid Conversation = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid MessageId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid Recipient = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    private static IReadOnlyDictionary<string, string> Wire(DateTime createdAt, Guid id, string sender, string preview)
    {
        var payload = ChatHandlers.ChatPush(Recipient, Conversation, new Message { Id = id, CreatedAt = createdAt }, sender, preview);
        return PushContract.Build(payload, Recipient, payload.Kind!, createdAt).Data;
    }

    [Fact]
    public void WithMessage_CarriesIdAndUnixMs()
    {
        var data = Wire(Dates.Utc(2026, 11, 5, 10, 0, 0).AddMilliseconds(200), MessageId, "Asha", "Rent 6000");

        Assert.Equal("chat_message", data["notification_type"]);
        Assert.Equal(Recipient.ToString("D"), data["uid"]);
        Assert.Equal(Conversation.ToString(), data["conversation_id"]);
        Assert.Equal("Asha", data["title"]);
        Assert.Equal("Rent 6000", data["body"]);
        Assert.Equal(MessageId.ToString(), data["message_id"]);
        Assert.Equal("1793872800200", data["created_at"]);
        Assert.False(data.ContainsKey("action_route"));
    }

    [Fact]
    public void OrderKey_LaterMessageSortsAfter()
    {
        var first = Wire(Dates.Utc(2026, 11, 5, 10), MessageId, "A", "Yes available");
        var second = Wire(Dates.Utc(2026, 11, 5, 10).AddMilliseconds(200), Guid.NewGuid(), "A", "Rent 6000");

        Assert.True(long.Parse(first["created_at"]) < long.Parse(second["created_at"]));
    }

    // No inbox row, no expiry (the whole retry ladder), one outbox key per message, a name even when it cannot be read.
    [Fact]
    public void The_chat_push_is_an_outbox_row_without_inbox_row_or_expiry()
    {
        var payload = ChatHandlers.ChatPush(Recipient, Conversation, new Message { Id = MessageId, CreatedAt = Dates.Utc(2026, 11, 5, 10) }, null, "Hi");

        Assert.Equal(InboxPushKeys.Chat(MessageId), payload.Key);
        Assert.Equal(NotificationTypes.ChatMessage, payload.Kind);
        Assert.Equal("Someone", payload.Title);
        Assert.Null(payload.NotificationId);
        Assert.Null(payload.ExpiresAtUtc);
        Assert.Null(payload.Route);
        Assert.True(payload.Key.Length <= 120);
    }
}
