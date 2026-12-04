using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Perf;

// Broadcast and new job go through the one push pipeline as pages: one outbox row per 500 recipients.
public class BroadcastBatchSendTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static Guid User(int i) => new(i, 0, 0, new byte[8]);

    private sealed class Store(IReadOnlyDictionary<Guid, string[]> tokens) : IPushDeliveryStore
    {
        public int TokenQueries { get; private set; }
        public int MarkCalls { get; private set; }
        public List<string> Marked { get; } = [];

        public Task<IReadOnlyList<(Guid UserId, string Token)>> GetTokensAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
        {
            TokenQueries++;
            return Task.FromResult<IReadOnlyList<(Guid, string)>>(
                userIds.Where(tokens.ContainsKey).SelectMany(u => tokens[u].Select(t => (u, t))).ToList());
        }

        public Task<IReadOnlyDictionary<Guid, string>> GetNotificationTypesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());

        public Task MarkInvalidAsync(IReadOnlyCollection<string> t, CancellationToken ct)
        {
            MarkCalls++;
            Marked.AddRange(t);
            return Task.CompletedTask;
        }

        public Task<IReadOnlySet<Guid>> GetEndedRingOffersAsync(IReadOnlyCollection<Guid> offerIds, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<IReadOnlySet<Guid>> GetSeekersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<Guid>>(userIds.ToHashSet());
    }

    private sealed class Fcm(Func<FcmMessageSpec, FcmSendOutcome> decide) : IFcmService
    {
        public List<FcmMessageSpec> Sent { get; } = [];
        public int Calls { get; private set; }

        public Task<IReadOnlyList<FcmSendOutcome>> SendEachAsync(IReadOnlyList<FcmMessageSpec> messages, CancellationToken ct = default)
        {
            Calls++;
            Sent.AddRange(messages);
            return Task.FromResult<IReadOnlyList<FcmSendOutcome>>(messages.Select(decide).ToList());
        }

        public Task<bool> SendAsync(string token, string title, string body, string notificationType, IDictionary<string, string>? data = null) => throw new NotSupportedException();
        public Task<bool> SendAsync(string token, string title, string body, string notificationType, NotificationDestination destination) => throw new NotSupportedException();
        public Task<bool> SendToTopicAsync(string topic, string title, string body, IDictionary<string, string>? data = null) => throw new NotSupportedException();
    }

    // Exactly what the jsonb_build_object of PushFanOut writes.
    private static OutboxPushPayload PageAsStored(params Guid[] users)
    {
        var json = "{\"key\":\"bc:ab:0\",\"tag\":\"bc:ab\",\"body\":\"News\",\"kind\":\"Broadcast\",\"route\":null,\"title\":\"Hi\","
            + "\"userId\":\"00000000-0000-0000-0000-000000000000\",\"argsJson\":null,\"attempt\":0,\"userIds\":["
            + string.Join(",", users.Select(u => $"\"{u:D}\"")) + "]}";
        return JsonSerializer.Deserialize<OutboxPushPayload>(json, Json)!;
    }

    private static Task<PushBatchResult> Run(OutboxPushPayload page, Store store, Fcm fcm)
        => PushBatchProcessor.RunAsync([new PushDelivery(1, page, 0)], store, fcm, NullLogger.Instance, Now, CancellationToken.None);

    [Fact]
    public async Task A_page_is_not_dead_and_reaches_every_token_with_its_own_recipient_id()
    {
        var store = new Store(new Dictionary<Guid, string[]> { [User(1)] = ["t1", "t1b"], [User(2)] = ["dead"], [User(3)] = ["t3"] });
        var fcm = new Fcm(s => s.Token == "dead" ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Sent);
        var page = PageAsStored(User(1), User(2), User(3), User(4));
        Assert.True(PushBatchProcessor.IsPage(page));

        var result = await Run(page, store, fcm);

        Assert.Equal([PushVerdict.Ack], result.Verdicts);
        Assert.Empty(result.Replacements);
        Assert.Equal((1, 1, 1), (store.TokenQueries, fcm.Calls, store.MarkCalls));
        Assert.Equal(["dead"], store.Marked);
        Assert.Equal(["t1", "t1b", "dead", "t3"], fcm.Sent.Select(s => s.Token));
        Assert.Equal([User(1), User(1), User(2), User(3)], fcm.Sent.Select(s => Guid.Parse(s.Data["uid"])));
        Assert.All(fcm.Sent, s =>
        {
            Assert.Equal("broadcast", s.Data["notification_type"]);
            Assert.Equal(("Hi", "News"), (s.Data["title"], s.Data["body"]));
            Assert.Equal("bc:ab", s.Data["tag"]);
            Assert.Equal("bc:ab:0", s.Data["key"]);
            Assert.False(s.Data.ContainsKey("action_route"));
        });
    }

    // No resend to people already served: the retry carries only the users none of whose tokens took it.
    [Fact]
    public async Task A_partly_failed_page_goes_round_again_with_the_failed_users_only()
    {
        var store = new Store(new Dictionary<Guid, string[]> { [User(1)] = ["ok1"], [User(2)] = ["bad2"], [User(3)] = ["bad3", "ok3"] });
        var fcm = new Fcm(s => s.Token.StartsWith("ok") ? FcmSendOutcome.Sent : FcmSendOutcome.Failed);

        var result = await Run(PageAsStored(User(1), User(2), User(3)), store, fcm);

        Assert.Equal([PushVerdict.Retry], result.Verdicts);
        Assert.Equal([User(2)], result.Replacements[0].UserIds);
        Assert.Equal("bc:ab:0", result.Replacements[0].Key);
        Assert.Empty(store.Marked);
    }

    // The first publish is not confirmed (or throws): the original still names the served users, so it is never requeued.
    private sealed class FailsOnce(bool throws) : IConfirmedPublisher
    {
        public List<ConfirmedMessage> Confirmed { get; } = [];
        public int Calls { get; private set; }

        public Task<IReadOnlyList<PublishResult>> PublishBatchAsync(IReadOnlyList<ConfirmedMessage> messages, CancellationToken ct = default)
        {
            if (++Calls == 1)
            {
                if (throws) throw new InvalidOperationException("broker down");
                return Task.FromResult<IReadOnlyList<PublishResult>>(messages.Select(_ => new PublishResult(false, "nack")).ToList());
            }
            Confirmed.AddRange(messages);
            return Task.FromResult<IReadOnlyList<PublishResult>>(messages.Select(_ => new PublishResult(true)).ToList());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unconfirmed_page_retry_is_published_again_and_the_served_users_get_no_second_send(bool throws)
    {
        var store = new Store(new Dictionary<Guid, string[]> { [User(1)] = ["ok1"], [User(2)] = ["bad2"], [User(3)] = ["ok3"] });
        var fcm = new Fcm(s => s.Token.StartsWith("ok") ? FcmSendOutcome.Sent : FcmSendOutcome.Failed);
        var result = await Run(PageAsStored(User(1), User(2), User(3)), store, fcm);
        var body = JsonSerializer.Serialize(result.Replacements[0] with { Attempt = 1 }, Json);
        var publisher = new FailsOnce(throws);
        var acked = new List<ulong>();
        var requeued = new List<ulong>();
        var pauses = 0;

        await PushDeliveryWorkerService.SettleAsync(
            [new PushHop(7, new ConfirmedMessage(RabbitTopology.Exchange, RabbitTopology.Retry30Key, body, "bc:ab:0", 1), Partial: true)],
            publisher, tag => { acked.Add(tag); return Task.CompletedTask; }, tag => { requeued.Add(tag); return Task.CompletedTask; },
            _ => { pauses++; Assert.Empty(acked); return Task.CompletedTask; }, NullLogger.Instance, CancellationToken.None);

        Assert.Equal((2, 1), (publisher.Calls, pauses));
        Assert.Equal([7UL], acked);
        Assert.Empty(requeued);

        var again = JsonSerializer.Deserialize<OutboxPushPayload>(Assert.Single(publisher.Confirmed).Body, Json)!;
        fcm.Sent.Clear();
        await Run(again, store, fcm);
        Assert.Equal(["bad2"], fcm.Sent.Select(s => s.Token));
    }

    [Fact]
    public async Task An_unconfirmed_whole_message_is_requeued_and_shutdown_leaves_a_partial_one_unsettled()
    {
        var message = new ConfirmedMessage(RabbitTopology.Exchange, RabbitTopology.Retry30Key, "{}", "k", 1);
        var acked = new List<ulong>();
        var requeued = new List<ulong>();
        Task Ack(ulong tag) { acked.Add(tag); return Task.CompletedTask; }
        Task Requeue(ulong tag) { requeued.Add(tag); return Task.CompletedTask; }

        await PushDeliveryWorkerService.SettleAsync([new PushHop(1, message, Partial: false)], new FailsOnce(false), Ack, Requeue,
            _ => throw new InvalidOperationException("no pause for a whole message"), NullLogger.Instance, CancellationToken.None);
        Assert.Equal([1UL], requeued);

        requeued.Clear();
        await Assert.ThrowsAsync<OperationCanceledException>(() => PushDeliveryWorkerService.SettleAsync(
            [new PushHop(2, message, Partial: true)], new FailsOnce(false), Ack, Requeue,
            _ => throw new OperationCanceledException(), NullLogger.Instance, CancellationToken.None));
        Assert.Empty(acked);
        Assert.Empty(requeued);
    }

    // 12,001 users in pages of 500: every user once.
    [Fact]
    public async Task Many_pages_reach_every_user_exactly_once()
    {
        var users = Enumerable.Range(1, 12_001).Select(User).ToList();
        var store = new Store(users.ToDictionary(u => u, u => new[] { "tok-" + u.ToString("N") }));
        var fcm = new Fcm(_ => FcmSendOutcome.Sent);

        foreach (var chunk in users.Chunk(OutboxTargets.FanOutPageSize))
            await Run(PageAsStored(chunk), store, fcm);

        Assert.Equal(25, store.TokenQueries);
        Assert.Equal(users.Count, fcm.Sent.Select(s => s.Token).Distinct().Count());
        Assert.Equal(users.Count, fcm.Sent.Count);
    }

    [Fact]
    public void The_broadcast_statement_has_its_own_timeout_and_gives_the_pooled_context_its_old_one_back()
    {
        Assert.Equal(60, PushFanOut.BroadcastTimeoutSeconds);
        var src = File.ReadAllText(Path.Combine(
            RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(), "RentNearBy.Infrastructure", "Services", "PushFanOut.cs"));
        Assert.Contains("db.Database.SetCommandTimeout(BroadcastTimeoutSeconds);", src);
        Assert.Contains("db.Database.SetCommandTimeout(previous);", src);
    }

    // Shape only: the statements have not been run against PostgreSQL.
    [Fact]
    public void The_broadcast_is_one_statement_with_inbox_rows_and_pages()
    {
        var sql = PushFanOut.BroadcastSql;
        Assert.Contains("SELECT DISTINCT d.\"UserId\" AS id FROM \"DeviceTokens\" d WHERE d.\"IsValid\"", sql);
        Assert.Contains("INSERT INTO \"NotificationEvents\"", sql);
        Assert.Contains("INSERT INTO \"OutboxMessages\"", sql);
        Assert.Contains("(row_number() OVER (ORDER BY r.id) - 1) / @size", sql);
        Assert.Contains("make_interval(secs => p.page * @spacing)", sql);
        Assert.Contains("ON CONFLICT (\"Key\") DO NOTHING", sql);
        Assert.Contains("AS \"Pages\"", sql);
        Assert.DoesNotContain(";", sql);
        foreach (var name in new[] { "'key'", "'userId'", "'title'", "'body'", "'route'", "'argsJson'", "'tag'", "'attempt'", "'kind'", "'userIds'" })
            Assert.Contains(name, sql);
    }

    [Theory]
    [InlineData(" ", "b", "Title is required")]
    [InlineData("t", " ", "Body is required")]
    [InlineData("t", "b", null)]
    public void Broadcast_text_is_validated(string title, string body, string? error)
        => Assert.Equal(error, BroadcastHandlers.Validate(new BroadcastHandlers.BroadcastRequest(title, body)));

    [Fact]
    public void Broadcast_text_has_a_length_limit_that_fits_one_message()
    {
        Assert.NotNull(BroadcastHandlers.Validate(new BroadcastHandlers.BroadcastRequest(new string('t', 101), "b")));
        Assert.NotNull(BroadcastHandlers.Validate(new BroadcastHandlers.BroadcastRequest("t", new string('b', 1001))));
        Assert.Null(BroadcastHandlers.Validate(new BroadcastHandlers.BroadcastRequest(new string('t', 100), new string('b', 1000))));
        var data = PushContract.Build(PageAsStored(User(1)) with { Title = new string('अ', 100), Body = new string('अ', 1000) },
            User(1), NotificationTypes.Broadcast, Now).Data;
        Assert.True(PushContract.Size(data) <= PushContract.MaxDataBytes);
    }
}
