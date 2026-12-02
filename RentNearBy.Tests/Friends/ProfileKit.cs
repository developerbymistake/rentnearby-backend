using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

public sealed class RecordingViews : IProfileViewRecorder
{
    public List<(Guid Viewer, Guid Viewed)> Calls { get; } = [];

    public void Record(Guid viewerId, Guid viewedId) => Calls.Add((viewerId, viewedId));
}

public sealed class CountingReconcile : IOutingLockReconcile
{
    public int Ensures { get; private set; }

    public Task<OutingLockResult> ApplyAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(OutingLockResult.None);

    public Task EnsureAsync(Guid userId, CancellationToken ct = default)
    {
        Ensures++;
        return Task.CompletedTask;
    }

    public Task ReconcileAllAsync(CancellationToken ct = default) => Task.CompletedTask;
}

// One city answers every point inside its 30 km box; elsewhere "outside every guard"; down = unavailable.
public sealed class OneCityResolver(bool available = true) : ICityResolver
{
    public static readonly TripCityInfo Nainital = new() { CityKey = 210000001, Name = "Nainital", StateName = "Uttarakhand", Latitude = 29.38, Longitude = 79.45 };
    public static readonly TripCityInfo Almora = new() { CityKey = 210000002, Name = "Almora", StateName = "Uttarakhand", Latitude = 29.6, Longitude = 79.66 };

    public double BoxKm => 30;

    public Task<CityPin> ResolveAsync(double lat, double lng)
    {
        if (!available) return Task.FromResult(new CityPin(false, null));
        if (Math.Abs(lat - Nainital.Latitude) < 0.05 && Math.Abs(lng - Nainital.Longitude) < 0.05) return Task.FromResult(new CityPin(true, Nainital));
        if (Math.Abs(lat - Almora.Latitude) < 0.05 && Math.Abs(lng - Almora.Longitude) < 0.05) return Task.FromResult(new CityPin(true, Almora));
        return Task.FromResult(new CityPin(true, null));
    }

    public Task<CityPin> FindAsync(long cityKey)
        => Task.FromResult(new CityPin(available, cityKey == Nainital.CityKey ? Nainital : cityKey == Almora.CityKey ? Almora : null));

    public Task<IReadOnlyList<T>> FilterAsync<T>(IEnumerable<T> items, Func<T, (double Lat, double Lng)?> point, long cityKey)
        => Task.FromResult<IReadOnlyList<T>>([]);

    public Task WarmAsync(double lat, double lng) => Task.CompletedTask;
}

// SocialProfileService over one context with the real head / counts reads (BE-3) and recording seams.
public sealed class ProfileKit
{
    public ProfileKit(ApplicationDbContext db, bool paymentOn = true, PlanCatalogSnapshot? catalog = null, TimeProvider? clock = null)
    {
        Districts = new OwnDistrictResolver(new FakeCityCatalog(), new UnitOfWork(db), db, new MemoryCache(new MemoryCacheOptions()));
        var payment = new FixedPaymentFeature(paymentOn ? PaymentFeatureStates.On() : PaymentFeatureStates.Off());
        var inputs = new SeekerPlanInputs(new FixedPlanCatalog(catalog ?? new PlanCatalogSnapshot([])), payment);
        Facts = new OutingLimitFacts(db, inputs, TimeProvider.System);
        Limits = new SeekerLimitsService(Facts, inputs);
        Plus = new PlusPlans(payment);
        Service = new SocialProfileService(db, Limits, Facts, Reconcile, new FriendRelationReader(db), Views, new ReturningAccount(db),
            new OneCityResolver(), Districts, Plus, clock ?? TimeProvider.System, NullLogger<SocialProfileService>.Instance);
    }

    public OwnDistrictResolver Districts { get; }
    public OutingLimitFacts Facts { get; }
    public SeekerLimitsService Limits { get; }
    public PlusPlans Plus { get; }
    public RecordingViews Views { get; } = new();
    public CountingReconcile Reconcile { get; } = new();
    public SocialProfileService Service { get; }
}
