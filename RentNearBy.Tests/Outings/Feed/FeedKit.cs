using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// Builds the feed reader by hand for integration tests. Each test seeds its outings in its own city key, so the shared test
// database never leaks another test's rows into a city page.
public static class FeedKit
{
    private static long _city = 990_000_000 + Random.Shared.Next(0, 1_000_000) * 10L;

    public static long NewCity() => Interlocked.Increment(ref _city);

    public sealed class Payment(bool on) : IPaymentFeatureReader
    {
        public Task<PaymentFeatureState> GetAsync() => Task.FromResult(new PaymentFeatureState(on, 0, null, "Play"));

        public void Invalidate()
        {
        }
    }

    public sealed class Catalog(params TripCityInfo[] cities) : ITripCityCatalog
    {
        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default)
            => Task.FromResult<TripCityCatalogSnapshot?>(new TripCityCatalogSnapshot { Cities = cities.ToList(), Count = cities.Length });

        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default)
            => Task.FromResult((true, cities.FirstOrDefault(c => c.CityKey == cityKey)));

        public Task InvalidateAsync() => Task.CompletedTask;
    }

    public static IServiceScopeFactory Scopes(Func<ApplicationDbContext> create)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => create());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    // The head statement of the request: the viewer's profile row on the reader's own context (ONE statement, like the real
    // OutingLimitFacts.HeadAsync). Null for an unknown user.
    public sealed class ProfileFacts(ApplicationDbContext ctx) : IOutingLimitFacts
    {
        public async Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default)
        {
            var profile = await ctx.Set<UserProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
            return profile is null
                ? null
                : new MeHead(userId, "Viewer", null, null, DateTime.UtcNow.AddYears(-1), 0, null, null, null, null, false, false, null, false, null,
                    profile, DateTime.UtcNow);
        }

        public Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(OwnerCounts.Zero);
    }

    // City key -> district; ids in Active are the active districts. Counts its calls (the real resolver is memoised).
    public sealed class Districts : IOwnDistrict
    {
        public Dictionary<long, DistrictRefDto?> ByCity { get; } = [];
        public Dictionary<Guid, DistrictRefDto> Active { get; } = [];
        public bool CatalogDown { get; set; }

        public static DistrictRefDto New(string name) => new() { Id = Guid.NewGuid(), Name = name };

        public Districts With(long city, DistrictRefDto? district)
        {
            ByCity[city] = district;
            if (district is not null) Active[district.Id] = district;
            return this;
        }

        public Task<DistrictAnswer> OfViewerAsync(Guid? ownDistrictId, CancellationToken ct = default)
            => Task.FromResult(ownDistrictId is { } id && Active.TryGetValue(id, out var own)
                ? new DistrictAnswer(DistrictLookup.Found, own, null)
                : new DistrictAnswer(DistrictLookup.NoOwnDistrict, null, null));

        public Task<DistrictRefDto?> OfPointAsync(double latitude, double longitude, CancellationToken ct = default)
            => Task.FromResult<DistrictRefDto?>(null);

        public Task<DistrictAnswer> OfCityAsync(long cityKey, CancellationToken ct = default)
        {
            if (CatalogDown) return Task.FromResult(new DistrictAnswer(DistrictLookup.CatalogUnavailable, null, cityKey));
            if (!ByCity.TryGetValue(cityKey, out var district)) return Task.FromResult(new DistrictAnswer(DistrictLookup.UnknownCity, null, cityKey));
            return Task.FromResult(district is null
                ? new DistrictAnswer(DistrictLookup.NoDistrict, null, cityKey)
                : new DistrictAnswer(DistrictLookup.Found, district, cityKey));
        }

        public Task<DistrictRefDto?> FindActiveAsync(Guid districtId, CancellationToken ct = default)
            => Task.FromResult(Active.GetValueOrDefault(districtId));
    }

    // An active district row without a boundary (the list rule compares district ids only) and its ref.
    public static async Task<DistrictRefDto> DistrictRowAsync(ApplicationDbContext db, bool active = true)
    {
        var district = Districts.New("District " + Guid.NewGuid().ToString("N")[..8]);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO \"Districts\" (\"Id\", \"Name\", \"StateName\", \"IsActive\") VALUES ({district.Id}, {district.Name}, 'Test', {active})");
        return district;
    }

    public static OutingFeedReader Reader(
        TestDatabase db, ApplicationDbContext ctx, ISeekerLimits? limits = null, IFeedPageStore? store = null, ITripCityCatalog? catalog = null,
        Func<ApplicationDbContext>? pageContext = null, OutingMetrics? metrics = null, IOwnDistrict? districts = null, TimeProvider? clock = null)
    {
        metrics ??= new OutingMetrics();
        var cache = new OutingFeedCache(store ?? new FeedCacheTests.MemoryStore { Down = true }, metrics, NullLogger<OutingFeedCache>.Instance);
        return new OutingFeedReader(ctx, Scopes(pageContext ?? db.CreateContext), cache, catalog ?? new Catalog(),
            limits ?? SocialTestSeams.Limits(4), new Payment(true), metrics, clock ?? TimeProvider.System, new ProfileFacts(ctx),
            districts ?? new Districts());
    }

    public static FeedQuery All(long? city = null, string sort = FeedSorts.Start, DateOnly? from = null, DateOnly? to = null, string? who = null)
        => new(FeedKinds.WireAll, city, who, false, null, null, OutingLimits.PageDefault, sort, from, to);

    public static FeedQuery DistrictEvents(Guid district) => new(OutingKinds.Event, null, null, false, null, null, OutingLimits.PageDefault,
        FeedSorts.Start, null, null, district);

    public static FeedQuery Plans(long city, string? who = null)
        => new(OutingKinds.Plan, city, who, false, null, null, OutingLimits.PageDefault);

    public static FeedQuery Events(long city) => new(OutingKinds.Event, city, null, false, null, null, OutingLimits.PageDefault);

    public static async Task<Guid> PlanAsync(ApplicationDbContext db, Guid owner, long city, string visibility = OutingVisibilities.Public,
        string joinGender = "A", Action<Trip>? change = null)
    {
        var trip = TripBuilder.Plan(owner, DateTime.UtcNow).Visible(visibility).For(joinGender)
            .With(t => { t.CityKey = city; change?.Invoke(t); }).Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task<Guid> EventAsync(ApplicationDbContext db, Guid owner, long city, Action<Trip>? change = null)
    {
        var trip = TripBuilder.Event(owner, DateTime.UtcNow).With(t => { t.CityKey = city; change?.Invoke(t); }).Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task<Guid> RoughAsync(ApplicationDbContext db, Guid owner, long city, Action<Trip>? change = null)
    {
        var trip = TripBuilder.RoughPlan(owner, nowUtc: DateTime.UtcNow).With(t => { t.CityKey = city; change?.Invoke(t); }).Build();
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return trip.Id;
    }

    public static async Task BlockAsync(ApplicationDbContext db, Guid blocker, Guid blocked)
    {
        db.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocker, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }
}
