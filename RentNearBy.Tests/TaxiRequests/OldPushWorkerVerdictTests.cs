using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.TaxiRequests;

// The guarantees of the removed notification.push worker, on the one pipeline: pushes of an inbox row with or without a token
// copy (role change). Delivered when any token took it, nothing to retry when every token is dead, a transient failure retries
// and keeps the copy.
public class InboxRowPushDeliveryTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid User = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
    private static readonly Guid NotificationId = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Store(string[] tokens, string? type = NotificationTypes.RoleRequestApproved) : IPushDeliveryStore
    {
        public List<string> Invalid { get; } = [];

        public Task<IReadOnlyList<(Guid UserId, string Token)>> GetTokensAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<(Guid, string)>>(tokens.Select(t => (User, t)).ToList());

        public Task<IReadOnlyDictionary<Guid, string>> GetNotificationTypesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                type == null ? new Dictionary<Guid, string>() : new Dictionary<Guid, string> { [NotificationId] = type });

        public Task MarkInvalidAsync(IReadOnlyCollection<string> t, CancellationToken ct)
        {
            Invalid.AddRange(t);
            return Task.CompletedTask;
        }

        public Task<IReadOnlySet<Guid>> GetEndedRingOffersAsync(IReadOnlyCollection<Guid> offerIds, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<IReadOnlySet<Guid>> GetSeekersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<Guid>>(userIds.ToHashSet());
    }

    // "ok" = sent, "dead" = rejected token, anything else = transient failure.
    private sealed class Fcm : IFcmService
    {
        public List<FcmMessageSpec> Sent { get; } = [];

        public Task<IReadOnlyList<FcmSendOutcome>> SendEachAsync(IReadOnlyList<FcmMessageSpec> messages, CancellationToken ct = default)
        {
            Sent.AddRange(messages);
            return Task.FromResult<IReadOnlyList<FcmSendOutcome>>(messages.Select(m => m.Token.StartsWith("ok") ? FcmSendOutcome.Sent
                : m.Token.StartsWith("dead") ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Failed).ToList());
        }

        public Task<bool> SendAsync(string token, string title, string body, string notificationType, IDictionary<string, string>? data = null) => throw new NotSupportedException();
        public Task<bool> SendAsync(string token, string title, string body, string notificationType, NotificationDestination destination) => throw new NotSupportedException();
        public Task<bool> SendToTopicAsync(string topic, string title, string body, IDictionary<string, string>? data = null) => throw new NotSupportedException();
    }

    // The outbox payload InboxPush.Stage writes, read back as the consumer reads it.
    private static OutboxPushPayload Staged(IReadOnlyList<string>? copy = null)
    {
        var stored = JsonSerializer.Serialize(new OutboxPushPayload(
            $"ev:{NotificationId:N}", User, NotificationId, "Role updated", "Body", "/notifications", null, $"n:{NotificationId:N}", 0,
            NotificationTypes.RoleRequestApproved, TargetTokens: copy), Json);
        return JsonSerializer.Deserialize<OutboxPushPayload>(stored, Json)!;
    }

    private static Task<PushBatchResult> Run(OutboxPushPayload push, Store store, Fcm fcm)
        => PushBatchProcessor.RunAsync([new PushDelivery(1, push, 0)], store, fcm, NullLogger.Instance, Now, CancellationToken.None);

    // The user logged out between the event and the send: no token is found, nothing goes out.
    [Fact]
    public async Task A_queued_push_of_a_logged_out_user_finds_no_token()
    {
        var fcm = new Fcm();
        var result = await Run(Staged(), new Store([]), fcm);

        Assert.Equal([PushVerdict.Ack], result.Verdicts);
        Assert.Empty(fcm.Sent);
    }

    [Fact]
    public async Task The_token_copy_is_used_and_marked_keep_even_when_the_tokens_are_gone()
    {
        var fcm = new Fcm();
        var result = await Run(Staged(["ok-old"]), new Store([]), fcm);

        Assert.Equal([PushVerdict.Ack], result.Verdicts);
        var sent = Assert.Single(fcm.Sent);
        Assert.Equal("ok-old", sent.Token);
        Assert.Equal("1", sent.Data["keep"]);
        Assert.Equal("role_request_approved", sent.Data["notification_type"]);
        Assert.Equal(User.ToString("D"), sent.Data["uid"]);
    }

    [Fact]
    public async Task A_normal_push_carries_no_keep_flag()
    {
        var fcm = new Fcm();
        await Run(Staged(), new Store(["ok1"]), fcm);
        Assert.False(Assert.Single(fcm.Sent).Data.ContainsKey("keep"));
    }

    [Fact]
    public async Task A_transient_failure_retries_with_the_same_payload_and_copy()
    {
        var push = Staged(["boom"]);
        var result = await Run(push, new Store([]), new Fcm());

        Assert.Equal([PushVerdict.Retry], result.Verdicts);
        Assert.Empty(result.Replacements);
        Assert.Equal(["boom"], push.TargetTokens);
        Assert.Equal(RabbitTopology.Retry30Key, PushBatchProcessor.HopRoute(new PushDelivery(1, push, 0), PushVerdict.Retry, Now));
    }

    [Fact]
    public async Task Any_token_taking_it_is_delivery_and_dead_tokens_are_not_retried()
    {
        var store = new Store(["ok1", "boom"]);
        Assert.Equal([PushVerdict.Ack], (await Run(Staged(), store, new Fcm())).Verdicts);
        var dead = new Store(["dead1"]);
        Assert.Equal([PushVerdict.Ack], (await Run(Staged(), dead, new Fcm())).Verdicts);
        Assert.Equal(["dead1"], dead.Invalid);
    }

    [Fact]
    public async Task A_push_whose_inbox_row_is_gone_is_dropped()
    {
        var fcm = new Fcm();
        Assert.Equal([PushVerdict.Ack], (await Run(Staged(), new Store(["ok1"], type: null), fcm)).Verdicts);
        Assert.Empty(fcm.Sent);
    }
}
