using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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

    public static OutingFeedReader Reader(
        TestDatabase db, ApplicationDbContext ctx, ISeekerLimits? limits = null, IFeedPageStore? store = null, ITripCityCatalog? catalog = null,
        Func<ApplicationDbContext>? pageContext = null, OutingMetrics? metrics = null)
    {
        metrics ??= new OutingMetrics();
        var cache = new OutingFeedCache(store ?? new FeedCacheTests.MemoryStore { Down = true }, metrics, NullLogger<OutingFeedCache>.Instance);
        return new OutingFeedReader(ctx, Scopes(pageContext ?? db.CreateContext), cache, catalog ?? new Catalog(),
            limits ?? SocialTestSeams.Limits(4), new Payment(true), metrics, TimeProvider.System);
    }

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

    public static async Task<Guid> EventAsync(ApplicationDbContext db, Guid owner, long city)
    {
        var trip = TripBuilder.Event(owner, DateTime.UtcNow).With(t => t.CityKey = city).Build();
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
