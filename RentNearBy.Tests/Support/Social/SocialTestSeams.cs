using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Support.Social;

// Seams of the social feature for tests that build services by hand.
public sealed class FixedSeekerLimits(SeekerLimits limits) : ISeekerLimits
{
    public Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

    public Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

    public SeekerLimits ComputeFrom(MeHead head) => limits;
}

public sealed class RecordingSocialRealtime : ISocialRealtime
{
    public List<SocialHubEvent> Sent { get; } = [];

    public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events)
    {
        Sent.AddRange(events);
        return Task.CompletedTask;
    }
}

public static class SocialTestSeams
{
    // The seeded Free or Plus numbers with the given plan and event limits.
    public static ISeekerLimits Limits(int plans, bool plus = false, int? events = null) => new FixedSeekerLimits(SeekerLimitsOf(plans, plus, events));

    public static SeekerLimits SeekerLimitsOf(int plans, bool plus = false, int? events = null) => plus
        ? new SeekerLimits(true, false, plans, events ?? 6, 10, 10, 10, true, true, true, true, true, true, OwnerPlanCardStates.Plus, Dates.Far, 4, 10, 2, 6, Rides: 6, FreeRides: 1, PaidRides: 6)
        : new SeekerLimits(false, true, plans, events ?? 2, 2, 3, 3, false, false, false, false, false, false, OwnerPlanCardStates.Free, null, 4, 10, 2, 6, Rides: 1, FreeRides: 1, PaidRides: 6);

    public static SocialAfterCommit AfterCommit(ApplicationDbContext ctx, RecordingSocialRealtime? realtime = null, RecordingLiveHints? hints = null)
        => new(ctx, realtime ?? new RecordingSocialRealtime(), hints ?? new RecordingLiveHints(), new NoticeWriter(ctx));

    public static TripGroupChat GroupChat(ApplicationDbContext ctx, SocialAfterCommit afterCommit) => new(ctx, afterCommit);

    // The real quota. Without a Redis connection it decides in the database (the path of a stopped Redis).
    public static DirectTextQuota DirectQuota(ApplicationDbContext ctx, TimeProvider? clock = null, StackExchange.Redis.IConnectionMultiplexer? redis = null)
        => new(ctx, new RentNearBy.Infrastructure.Services.RedisGuarded(redis, clock), clock ?? TimeProvider.System);
}
