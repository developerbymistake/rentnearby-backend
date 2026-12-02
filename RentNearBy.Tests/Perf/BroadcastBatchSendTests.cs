using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Support;
using StackExchange.Redis;

namespace RentNearBy.Tests.Perf;

public class BroadcastBatchSendTests
{
    private static readonly Guid U1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid U2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid U3 = Guid.Parse("00000000-0000-0000-0000-000000000003");

    private static FcmMessageSpec Spec(string token)
        => new(token, "T", "B", new Dictionary<string, string> { ["notification_type"] = "broadcast" });

    private static BroadcastMessage First(int limit = 100) => new() { Title = "Hi", Body = "News", Limit = limit, BroadcastId = Guid.NewGuid() };

    [Fact]
    public void Tally_counts_sent_and_failed_and_collects_invalid_tokens()
    {
        var specs = new[] { Spec("a"), Spec("b"), Spec("c"), Spec("d") };
        var outcomes = new[] { FcmSendOutcome.Sent, FcmSendOutcome.InvalidToken, FcmSendOutcome.Failed, FcmSendOutcome.Sent };

        var (sent, failed, invalid) = BroadcastWorkerService.Tally(specs, outcomes);

        Assert.Equal(2, sent);
        Assert.Equal(2, failed);
        Assert.Equal(["b"], invalid);
    }

    [Fact]
    public void Tally_dedupes_invalid_tokens_but_counts_every_row_failed()
    {
        var specs = new[] { Spec("x"), Spec("x"), Spec("y") };
        var outcomes = new[] { FcmSendOutcome.InvalidToken, FcmSendOutcome.InvalidToken, FcmSendOutcome.InvalidToken };

        var (sent, failed, invalid) = BroadcastWorkerService.Tally(specs, outcomes);

        Assert.Equal(0, sent);
        Assert.Equal(3, failed);
        Assert.Equal(["x", "y"], invalid);
    }

    [Fact]
    public void Tally_whole_call_exception_counts_all_failed_with_no_invalidation()
    {
        var specs = new[] { Spec("a"), Spec("b") };

        var (sent, failed, invalid) = BroadcastWorkerService.Tally(specs, null);

        Assert.Equal(0, sent);
        Assert.Equal(2, failed);
        Assert.Empty(invalid);
    }

    [Fact]
    public async Task One_batch_uses_one_token_query_one_send_and_one_invalidation()
    {
        var repo = new FakeTokens([(U1, "t1"), (U1, "t1b"), (U2, "dead"), (U3, "t3")]);
        var fcm = new FakeFcm(s => s.Token == "dead" ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Sent);

        await BroadcastWorkerService.ProcessBatchAsync(First(), UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), null);

        Assert.Equal(1, repo.PagedCalls);
        Assert.Equal(1, repo.ByUserIdsCalls);
        Assert.Equal(1, fcm.Calls);
        Assert.Equal(1, repo.MarkManyCalls);
        Assert.Equal(["dead"], repo.Marked);
        Assert.Equal(["t1", "t1b", "dead", "t3"], fcm.Sent.Select(s => s.Token));
        Assert.All(fcm.Sent, s =>
        {
            Assert.Equal("Hi", s.Title);
            Assert.Equal("News", s.Body);
            Assert.Null(s.Tag);
            Assert.Equal(new Dictionary<string, string> { ["notification_type"] = "broadcast" }, s.Data);
        });
    }

    [Fact]
    public async Task No_invalid_tokens_means_no_invalidation_call()
    {
        var repo = new FakeTokens([(U1, "t1")]);
        var fcm = new FakeFcm(_ => FcmSendOutcome.Failed);

        await BroadcastWorkerService.ProcessBatchAsync(First(), UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), null);

        Assert.Equal(1, fcm.Calls);
        Assert.Equal(0, repo.MarkManyCalls);
    }

    [Fact]
    public async Task Send_exception_invalidates_nothing()
    {
        var repo = new FakeTokens([(U1, "t1")]);
        var fcm = new FakeFcm(_ => throw new InvalidOperationException("boom"));

        await BroadcastWorkerService.ProcessBatchAsync(First(), UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), null);

        Assert.Equal(0, repo.MarkManyCalls);
    }

    [Fact]
    public async Task Three_page_chain_reaches_every_user_exactly_once_even_when_page_one_kills_tokens()
    {
        var users = Enumerable.Range(1, 10_010).Select(i => new Guid(i, 0, 0, new byte[8])).ToList();
        var repo = new FakeTokens(users.Select(u => (u, "tok-" + u.ToString("N"))).ToList());
        var killed = users.Take(5000).Where((_, i) => i % 7 == 0).Select(u => "tok-" + u.ToString("N")).ToHashSet();
        var fcm = new FakeFcm(s => killed.Contains(s.Token) ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Sent);
        var publisher = new FakePublisher();
        var redis = new FakeRedis();

        var queue = new Queue<BroadcastMessage>([First(BroadcastWorkerService.PageMax)]);
        var pages = 0;
        while (queue.Count > 0)
        {
            await BroadcastWorkerService.ProcessBatchAsync(queue.Dequeue(), UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher,
                redis.Connection.GetDatabase());
            pages++;
            foreach (var m in publisher.Drain()) queue.Enqueue(m);
        }

        Assert.Equal(3, pages);
        Assert.Equal(users.Count, fcm.Sent.Count);
        Assert.Equal(users.Count, fcm.Sent.Select(s => s.Token).Distinct().Count());
        Assert.Equal(killed.Count, repo.Marked.Count);
    }

    [Fact]
    public async Task A_full_page_publishes_exactly_one_next_message_and_a_short_page_none()
    {
        var repo = new FakeTokens([(U1, "t1"), (U2, "t2"), (U3, "t3")]);
        var fcm = new FakeFcm(_ => FcmSendOutcome.Sent);
        var publisher = new FakePublisher();
        var first = First(limit: 2);

        await BroadcastWorkerService.ProcessBatchAsync(first, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, null);
        var next = Assert.Single(publisher.Drain());
        Assert.Equal(first.BroadcastId, next.BroadcastId);
        Assert.Equal(U2, next.AfterUserId);
        Assert.Equal(("Hi", "News", 2), (next.Title, next.Body, next.Limit));
        Assert.Equal(BroadcastWorkerService.QueueName, publisher.Queues.Single());

        await BroadcastWorkerService.ProcessBatchAsync(next, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, null);
        Assert.Empty(publisher.Drain());
        Assert.Equal(["t1", "t2", "t3"], fcm.Sent.Select(s => s.Token));
    }

    [Fact]
    public async Task A_redelivered_page_whose_claim_exists_sends_nothing()
    {
        var repo = new FakeTokens([(U1, "t1")]);
        var fcm = new FakeFcm(_ => FcmSendOutcome.Sent);
        var redis = new FakeRedis();
        var msg = First();

        await BroadcastWorkerService.ProcessBatchAsync(msg, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), redis.Connection.GetDatabase());
        await BroadcastWorkerService.ProcessBatchAsync(msg, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), redis.Connection.GetDatabase());

        Assert.Equal(1, fcm.Calls);
        Assert.Equal(1, repo.PagedCalls);
        Assert.True(redis.Has(BroadcastWorkerService.ClaimKey(msg.BroadcastId, null)));
        Assert.Equal(TimeSpan.FromHours(1), redis.Store[BroadcastWorkerService.ClaimKey(msg.BroadcastId, null)].Ttl);
        Assert.Equal(BroadcastWorkerService.ClaimHandedOff, redis.Store[BroadcastWorkerService.ClaimKey(msg.BroadcastId, null)].Value);
    }

    [Fact]
    public async Task A_page_that_died_before_the_hand_off_is_done_again_on_redelivery()
    {
        var repo = new FakeTokens([(U1, "t1"), (U2, "t2")]) { FailPagedCalls = 1 };
        var fcm = new FakeFcm(_ => FcmSendOutcome.Sent);
        var publisher = new FakePublisher();
        var redis = new FakeRedis();
        var msg = First(limit: 1);
        var key = BroadcastWorkerService.ClaimKey(msg.BroadcastId, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => BroadcastWorkerService.ProcessBatchAsync(
            msg, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, redis.Connection.GetDatabase()));
        Assert.Equal(BroadcastWorkerService.ClaimStarted, redis.Store[key].Value);
        Assert.Empty(publisher.Drain());
        Assert.Equal(0, fcm.Calls);

        await BroadcastWorkerService.ProcessBatchAsync(
            msg, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, redis.Connection.GetDatabase());
        Assert.Equal(U1, Assert.Single(publisher.Drain()).AfterUserId);
        Assert.Equal(["t1"], fcm.Sent.Select(s => s.Token));
        Assert.Equal(BroadcastWorkerService.ClaimHandedOff, redis.Store[key].Value);

        await BroadcastWorkerService.ProcessBatchAsync(
            msg, UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, redis.Connection.GetDatabase());
        Assert.Empty(publisher.Drain());
        Assert.Equal(1, fcm.Calls);
    }

    [Fact]
    public void A_failed_page_is_requeued_once_only()
    {
        Assert.True(BroadcastWorkerService.RequeueOnFailure(redelivered: false));
        Assert.False(BroadcastWorkerService.RequeueOnFailure(redelivered: true));
    }

    [Fact]
    public async Task Redis_down_still_sends_the_page()
    {
        var repo = new FakeTokens([(U1, "t1")]);
        var fcm = new FakeFcm(_ => FcmSendOutcome.Sent);
        var redis = new FakeRedis { Fail = true };

        await BroadcastWorkerService.ProcessBatchAsync(First(), UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, new FakePublisher(), redis.Connection.GetDatabase());

        Assert.Equal(1, fcm.Calls);
    }

    [Fact]
    public async Task A_legacy_offset_message_is_ignored_and_a_legacy_first_page_starts_a_chain()
    {
        var repo = new FakeTokens([(U1, "t1"), (U2, "t2")]);
        var fcm = new FakeFcm(_ => FcmSendOutcome.Sent);
        var publisher = new FakePublisher();

        await BroadcastWorkerService.ProcessBatchAsync(new BroadcastMessage { Title = "Hi", Body = "News", Offset = 5000, Limit = 5000 },
            UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, null);
        Assert.Equal(0, repo.PagedCalls);
        Assert.Equal(0, fcm.Calls);

        await BroadcastWorkerService.ProcessBatchAsync(new BroadcastMessage { Title = "Hi", Body = "News", Offset = 0, Limit = 1 },
            UnitOfWorkProxy.Create(repo), fcm, NullLogger.Instance, publisher, null);
        var next = Assert.Single(publisher.Drain());
        Assert.NotEqual(Guid.Empty, next.BroadcastId);
        Assert.Equal(U1, next.AfterUserId);
    }

    [Fact]
    public void Old_in_flight_json_still_deserialises()
    {
        var msg = JsonSerializer.Deserialize<BroadcastMessage>("""{"Title":"T","Body":"B","Offset":10000,"Limit":5000}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal((10000, 5000, Guid.Empty, (Guid?)null), (msg.Offset, msg.Limit, msg.BroadcastId, msg.AfterUserId));
    }

    [Fact]
    public async Task Handler_publishes_one_message_and_keeps_the_response_shape()
    {
        var repo = new FakeTokens(Enumerable.Range(1, 12_001).Select(i => (new Guid(i, 0, 0, new byte[8]), "t" + i)).ToList());
        var publisher = new FakePublisher();

        var result = await BroadcastHandlers.SendBroadcast(new BroadcastHandlers.BroadcastRequest(" Hi ", " News "),
            UnitOfWorkProxy.Create(repo), publisher, NullLoggerFactory.Instance);

        var msg = Assert.Single(publisher.Drain());
        Assert.Equal(("Hi", "News", 5000, (Guid?)null), (msg.Title, msg.Body, msg.Limit, msg.AfterUserId));
        Assert.NotEqual(Guid.Empty, msg.BroadcastId);
        var json = JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value).GetProperty("Data");
        Assert.Equal(3, json.GetProperty("queued").GetInt32());
        Assert.Equal(12_001, json.GetProperty("totalUsers").GetInt32());
    }

    [Fact]
    public void Repository_pages_by_user_id_keyset_not_offset()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "RentNearBy.Infrastructure", "Repositories", "DeviceTokenRepository.cs"));
        var body = src[src.IndexOf("GetValidTokenUserIdsAfterAsync", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("ToListAsync", StringComparison.Ordinal)];
        Assert.Contains("d.UserId > afterUserId.Value", body);
        Assert.Contains("OrderBy(id => id)", body);
        Assert.DoesNotContain("Skip(", body);
        Assert.DoesNotContain("GetValidTokenUserIdsPagedAsync", src);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private sealed class FakeTokens(IReadOnlyList<(Guid UserId, string Token)> rows) : IDeviceTokenRepository
    {
        private readonly HashSet<string> _dead = [];
        public int PagedCalls { get; private set; }
        public int FailPagedCalls { get; set; }
        public int ByUserIdsCalls { get; private set; }
        public int MarkManyCalls { get; private set; }
        public List<string> Marked { get; } = [];

        private IEnumerable<(Guid UserId, string Token)> Valid => rows.Where(r => !_dead.Contains(r.Token));

        public Task<IReadOnlyList<Guid>> GetValidTokenUserIdsAfterAsync(Guid? afterUserId, int limit)
        {
            PagedCalls++;
            if (FailPagedCalls-- > 0) throw new InvalidOperationException("db down");
            IReadOnlyList<Guid> page = Valid.Select(r => r.UserId).Distinct()
                .Where(u => afterUserId == null || u.CompareTo(afterUserId.Value) > 0)
                .OrderBy(u => u).Take(limit).ToList();
            return Task.FromResult(page);
        }

        public Task<IReadOnlyList<(Guid UserId, string Token)>> GetValidByUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
        {
            ByUserIdsCalls++;
            var set = userIds.ToHashSet();
            return Task.FromResult<IReadOnlyList<(Guid UserId, string Token)>>(Valid.Where(r => set.Contains(r.UserId)).ToList());
        }

        public Task<int> MarkInvalidManyAsync(IReadOnlyCollection<string> tokens, CancellationToken ct = default)
        {
            MarkManyCalls++;
            Marked.AddRange(tokens);
            foreach (var t in tokens) _dead.Add(t);
            return Task.FromResult(tokens.Count);
        }

        public Task<int> GetValidTokenUserCountAsync() => Task.FromResult(Valid.Select(r => r.UserId).Distinct().Count());

        public Task<IEnumerable<DeviceToken>> GetValidByUserIdAsync(Guid userId) => throw new NotSupportedException("per-user lookup is the N+1 path");
        public Task MarkInvalidAsync(string token) => throw new NotSupportedException("per-token update is the N+1 path");
        public Task UpsertAsync(Guid userId, string token) => throw new NotSupportedException();
        public Task DeleteByUserIdAsync(Guid userId) => throw new NotSupportedException();
        public Task DeleteForUserAsync(Guid userId, string token) => throw new NotSupportedException();
        public Task<IReadOnlyList<(Guid Id, string Token)>> GetValidTokensByRoleAfterAsync(Guid roleId, Guid? afterId, int limit) => throw new NotSupportedException();
    }

    private sealed class FakePublisher : IRabbitMqPublisher
    {
        private readonly List<string> _bodies = [];
        public List<string> Queues { get; } = [];

        public Task PublishAsync(string queue, string message)
        {
            Queues.Add(queue);
            _bodies.Add(message);
            return Task.CompletedTask;
        }

        public List<BroadcastMessage> Drain()
        {
            var list = _bodies.Select(b => JsonSerializer.Deserialize<BroadcastMessage>(b,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!).ToList();
            _bodies.Clear();
            return list;
        }
    }

    private sealed class FakeFcm(Func<FcmMessageSpec, FcmSendOutcome> decide) : IFcmService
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

    public class UnitOfWorkProxy : DispatchProxy
    {
        private IDeviceTokenRepository _tokens = null!;

        public static IUnitOfWork Create(IDeviceTokenRepository tokens)
        {
            var uow = DispatchProxy.Create<IUnitOfWork, UnitOfWorkProxy>();
            ((UnitOfWorkProxy)(object)uow)._tokens = tokens;
            return uow;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_DeviceTokens"
                ? _tokens
                : throw new NotSupportedException($"Unexpected unit-of-work call {targetMethod?.Name}");
    }
}
