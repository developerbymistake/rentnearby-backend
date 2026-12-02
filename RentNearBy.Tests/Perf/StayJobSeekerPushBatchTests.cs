using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Perf;

public class StayJobSeekerPushBatchTests
{
    private static readonly string Wire = NotificationTypes.ToWireValue(NotificationTypes.StayJobPosted);
    private static readonly Guid JobId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly NotificationDestination Destination =
        new(UserNotificationRoutes.JobDetail, JsonSerializer.Serialize(new { id = JobId }));

    [Fact]
    public void Batched_message_is_identical_to_the_old_per_token_message()
    {
        var now = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        var spec = StayJobPostedSeekerWorkerService.SpecFor("tok", "New job near stays", "Cook at Pine Stay, Nainital", Wire, Destination);

        var batched = FcmService.ToMessage(spec, now);
        var old = FcmService.DirectMessage("tok", "New job near stays", "Cook at Pine Stay, Nainital", Wire, Destination.ToFcmData(), now);

        Assert.Equal(old.Token, batched.Token);
        Assert.Equal((old.Notification.Title, old.Notification.Body), (batched.Notification.Title, batched.Notification.Body));
        Assert.Equal(old.Data.OrderBy(kv => kv.Key), batched.Data.OrderBy(kv => kv.Key));
        Assert.Equal(Wire, batched.Data["notification_type"]);
        Assert.Equal(UserNotificationRoutes.JobDetail, batched.Data["action_route"]);
        Assert.Equal(Destination.ActionArgumentsJson, batched.Data["action_args_json"]);
        Assert.Equal(3, batched.Data.Count);
        Assert.Equal(old.Android.Priority, batched.Android.Priority);
        Assert.Equal(old.Android.CollapseKey, batched.Android.CollapseKey);
        Assert.Equal(old.Android.TimeToLive, batched.Android.TimeToLive);
        var (o, b) = (old.Android.Notification, batched.Android.Notification);
        Assert.Equal((o.ChannelId, o.Sound, o.ClickAction, o.Tag, o.EventTimestamp), (b.ChannelId, b.Sound, b.ClickAction, b.Tag, b.EventTimestamp));
        Assert.Null(batched.Topic);
    }

    [Fact]
    public async Task Tokens_are_sent_in_batches_with_one_invalidation_per_batch()
    {
        var tokens = new FakeTokens(1201);
        var dead = new HashSet<string> { "t5", "t600", "t1200" };
        var fcm = new FakeFcm(s => dead.Contains(s.Token) ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Sent);

        await StayJobPostedSeekerWorkerService.FanOutAsync(tokens, fcm, NullLogger.Instance, JobId, "T", "B", Wire, Destination);

        Assert.Equal([500, 500, 201], fcm.BatchSizes);
        Assert.Equal(1201, fcm.Sent.Select(s => s.Token).Distinct().Count());
        Assert.Equal(0, fcm.SingleCalls);
        Assert.Equal(3, tokens.MarkBatches.Count);
        Assert.Equal(["t5", "t600", "t1200"], tokens.MarkBatches.SelectMany(b => b));
        Assert.All(fcm.Sent, s => Assert.Equal(Wire, s.Data["notification_type"]));
        Assert.Equal(3, tokens.PageCalls);
    }

    [Fact]
    public async Task A_thrown_batch_invalidates_nothing_and_the_next_batch_still_runs()
    {
        var tokens = new FakeTokens(700);
        var fcm = new FakeFcm(s => s.Token == "t3" ? FcmSendOutcome.InvalidToken : FcmSendOutcome.Sent) { ThrowOnCall = 1 };

        await StayJobPostedSeekerWorkerService.FanOutAsync(tokens, fcm, NullLogger.Instance, JobId, "T", "B", Wire, Destination);

        Assert.Equal(2, fcm.Calls);
        Assert.Empty(tokens.MarkBatches);
    }

    private sealed class FakeTokens(int count) : IDeviceTokenRepository
    {
        private readonly List<(Guid Id, string Token)> _rows = Enumerable.Range(1, count)
            .Select(i => (new Guid(i, 0, 0, new byte[8]), "t" + i)).ToList();
        public List<List<string>> MarkBatches { get; } = [];
        public int PageCalls { get; private set; }

        public Task<IReadOnlyList<(Guid Id, string Token)>> GetValidTokensByRoleAfterAsync(Guid roleId, Guid? afterId, int limit)
        {
            PageCalls++;
            Assert.Equal(UserRoles.SeekerId, roleId);
            IReadOnlyList<(Guid Id, string Token)> page = _rows.Where(r => afterId == null || r.Id.CompareTo(afterId.Value) > 0).Take(limit).ToList();
            return Task.FromResult(page);
        }

        public Task<int> MarkInvalidManyAsync(IReadOnlyCollection<string> tokens, CancellationToken ct = default)
        {
            MarkBatches.Add(tokens.ToList());
            return Task.FromResult(tokens.Count);
        }

        public Task<IReadOnlyList<Guid>> GetValidTokenUserIdsAfterAsync(Guid? afterUserId, int limit) => throw new NotSupportedException();
        public Task<IReadOnlyList<(Guid UserId, string Token)>> GetValidByUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetValidTokenUserCountAsync() => throw new NotSupportedException();
        public Task<IEnumerable<DeviceToken>> GetValidByUserIdAsync(Guid userId) => throw new NotSupportedException();
        public Task MarkInvalidAsync(string token) => throw new NotSupportedException("per-token update is the N+1 path");
        public Task UpsertAsync(Guid userId, string token) => throw new NotSupportedException();
        public Task DeleteByUserIdAsync(Guid userId) => throw new NotSupportedException();
        public Task DeleteForUserAsync(Guid userId, string token) => throw new NotSupportedException();
    }

    private sealed class FakeFcm(Func<FcmMessageSpec, FcmSendOutcome> decide) : IFcmService
    {
        public List<FcmMessageSpec> Sent { get; } = [];
        public List<int> BatchSizes { get; } = [];
        public int Calls { get; private set; }
        public int SingleCalls { get; private set; }
        public int ThrowOnCall { get; init; }

        public Task<IReadOnlyList<FcmSendOutcome>> SendEachAsync(IReadOnlyList<FcmMessageSpec> messages, CancellationToken ct = default)
        {
            Calls++;
            if (Calls == ThrowOnCall) throw new InvalidOperationException("fcm down");
            BatchSizes.Add(messages.Count);
            Sent.AddRange(messages);
            return Task.FromResult<IReadOnlyList<FcmSendOutcome>>(messages.Select(decide).ToList());
        }

        public Task<bool> SendAsync(string token, string title, string body, string notificationType, IDictionary<string, string>? data = null)
        {
            SingleCalls++;
            throw new NotSupportedException("per-token send");
        }

        public Task<bool> SendAsync(string token, string title, string body, string notificationType, NotificationDestination destination)
        {
            SingleCalls++;
            throw new NotSupportedException("per-token send");
        }

        public Task<bool> SendToTopicAsync(string topic, string title, string body, IDictionary<string, string>? data = null) => throw new NotSupportedException();
    }
}
