using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

public sealed class FakeTripClosure : ITripEnquiryClosure
{
    public int Blocks { get; private set; }

    public Task<IReadOnlyList<TripClosurePush>> OnListingsRemovedAsync(string kind, IReadOnlyCollection<Guid> listingIds) => Task.FromResult<IReadOnlyList<TripClosurePush>>([]);
    public Task<IReadOnlyList<TripClosurePush>> OnTripDeletedAsync(Guid tripId) => Task.FromResult<IReadOnlyList<TripClosurePush>>([]);
    public Task<IReadOnlyList<TripClosurePush>> OnTravellerDeletedAsync(Guid userId) => Task.FromResult<IReadOnlyList<TripClosurePush>>([]);

    public Task OnBlockAsync(Guid userA, Guid userB)
    {
        Blocks++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TripClosurePush>> OnTaxiRateClearedAsync(Guid taxiId) => Task.FromResult<IReadOnlyList<TripClosurePush>>([]);
    public Task AfterCommitAsync(IReadOnlyList<TripClosurePush> pushes) => Task.CompletedTask;
}

public sealed class FakePublisher : IRabbitMqPublisher
{
    public List<(string Queue, string Message)> Published { get; } = [];

    public Task PublishAsync(string queue, string message)
    {
        Published.Add((queue, message));
        return Task.CompletedTask;
    }
}

public sealed class RecordingBlockParticipant : IUserBlockParticipant
{
    public List<(Guid Blocker, Guid Blocked)> Calls { get; } = [];

    public Task OnBlockedAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
    {
        Calls.Add((blockerId, blockedId));
        return Task.CompletedTask;
    }
}

public sealed class FriendPayment(bool on) : IPaymentFeatureReader
{
    public Task<PaymentFeatureState> GetAsync() => Task.FromResult(new PaymentFeatureState(on, 0, null, "Play"));

    public void Invalidate()
    {
    }
}

// One set of friend services over one context, with recording seams. Free numbers by default (2 requests a day).
public sealed class FriendKit(ApplicationDbContext db, bool plus = false, bool paymentOn = true)
{
    public RecordingNoticeWriter Notices { get; } = new();
    public RecordingLiveHints Hints { get; } = new();
    public FakeTripClosure Closure { get; } = new();
    public FakePublisher Publisher { get; } = new();
    public RecordingBlockParticipant Participant { get; } = new();
    public ISeekerLimits Limits { get; } = SocialTestSeams.Limits(4, plus);

    public PlusPlans Plus => new(new FriendPayment(paymentOn));
    public FriendFindService Find => new(db, Plus);
    public FriendRequestService Requests => new(db, Notices, Hints, Limits, Plus, NullLogger<FriendRequestService>.Instance);
    public FriendListService Lists => new(db, Hints, Plus, NullLogger<FriendListService>.Instance);
    public FriendQuotaReader Quota => new(db, Limits);
    public FriendRelationReader Relations => new(db);
    public FriendGraph Graph => new(db);
    public UserBlockService Blocks => new(db, [Participant], Closure, Hints, NullLogger<UserBlockService>.Instance);
    public UserReportService Reports => new(db, Publisher, new MemoryCache(new MemoryCacheOptions()), NullLogger<UserReportService>.Instance);
}
