using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Support.Outings;

// A real OutingService on one context with the real limit guard (owner advisory lock), for parallel create tests.
public static class OutingServiceKit
{
    private static readonly OutingPlaceRef Refs = new(Encoding.UTF8.GetBytes("integration-test-key-0123456789abcdef"));

    public static OutingService Service(ApplicationDbContext ctx, ISeekerLimits limits)
    {
        var reader = new OutingReader(ctx, limits, new ConfigurationBuilder().Build(), TimeProvider.System);
        var ac = SocialTestSeams.AfterCommit(ctx);
        return new OutingService(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), new EventCityRule(new NoCity(), Refs),
            new OutingLimitGuard(ctx, limits), SocialTestSeams.GroupChat(ctx, ac), new NoNotices(), new NoticeWriter(ctx), new NoClosure(),
            new SavedJourneyRepository(ctx), new RecordingLiveHints(), reader, limits, TimeProvider.System, NullLogger<OutingService>.Instance);
    }

    public static CreateTripRequest Plan(string visibility, Guid? client = null) => new()
    {
        ClientTripId = client ?? Guid.NewGuid(), Kind = OutingKinds.WirePlan, Title = "Nainital with friends", About = "Lake walk.",
        Seats = 6, JoinGender = JoinGenders.Anyone, Visibility = visibility, CityKey = FakeCityCatalog.Nainital,
        When = new WhenRequest
        {
            Mode = OutingDateModes.WireExact, StartDate = IstTime.TodayIst(DateTime.UtcNow).AddDays(10),
            EndDate = IstTime.TodayIst(DateTime.UtcNow).AddDays(12),
        },
    };

    // One create on its own context, like one HTTP request: head first, then the service.
    public static async Task<OutingResult<OutingPageDto>> CreateAsync(TestDatabase db, Guid owner, ISeekerLimits limits, CreateTripRequest body)
    {
        await using var ctx = db.CreateContext();
        var service = Service(ctx, limits);
        var head = (await service.HeadAsync(owner))!;
        return await service.CreateAsync(owner, head, body);
    }

    private sealed class NoNotices : IOutingNotices
    {
        public Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default) => Task.CompletedTask;
        public Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoClosure : ITripEnquiryClosure
    {
        public Task<IReadOnlyList<TripClosurePush>> OnListingsRemovedAsync(string kind, IReadOnlyCollection<Guid> listingIds) => Empty();
        public Task<IReadOnlyList<TripClosurePush>> OnTripDeletedAsync(Guid tripId) => Empty();
        public Task<IReadOnlyList<TripClosurePush>> OnTravellerDeletedAsync(Guid userId) => Empty();
        public Task OnBlockAsync(Guid userA, Guid userB) => Task.CompletedTask;
        public Task<IReadOnlyList<TripClosurePush>> OnTaxiRateClearedAsync(Guid taxiId) => Empty();
        public Task AfterCommitAsync(IReadOnlyList<TripClosurePush> pushes) => Task.CompletedTask;
        private static Task<IReadOnlyList<TripClosurePush>> Empty() => Task.FromResult<IReadOnlyList<TripClosurePush>>([]);
    }

    private sealed class NoCity : ICityResolver
    {
        public double BoxKm => 30;
        public Task<CityPin> ResolveAsync(double lat, double lng) => Task.FromResult(new CityPin(true, null));
        public Task<CityPin> FindAsync(long cityKey) => Task.FromResult(new CityPin(true, null));
        public Task<IReadOnlyList<T>> FilterAsync<T>(IEnumerable<T> items, Func<T, (double Lat, double Lng)?> point, long cityKey)
            => Task.FromResult<IReadOnlyList<T>>([]);
        public Task WarmAsync(double lat, double lng) => Task.CompletedTask;
    }
}

// Fails the first command whose text contains the marker with a 40P01, as Postgres does for the losing side of a deadlock.
public sealed class DeadlockOnceInterceptor(string marker) : DbCommandInterceptor
{
    public int Fired;

    public static ApplicationDbContext Context(TestDatabase db, DeadlockOnceInterceptor interceptor)
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(db.ConnectionString!, o => o.UseNetTopologySuite())
            .AddInterceptors(interceptor)
            .Options);

    private void Hit(DbCommand command)
    {
        if (command.CommandText.Contains(marker, StringComparison.Ordinal) && Interlocked.CompareExchange(ref Fired, 1, 0) == 0)
            throw new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Hit(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Hit(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
