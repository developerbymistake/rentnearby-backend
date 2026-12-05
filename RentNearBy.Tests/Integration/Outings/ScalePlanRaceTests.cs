using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Integration.Outings;

// Many parallel creates of one owner never pass the plan or event limit (IOutingLimitGuard under the owner lock), and many
// parallel seat takes never pass Seats (IOutingSeats conditional UPDATE + ck_trips_members). Needs RENTNEARBY_TEST_DB.
public class ScalePlanLimitRaceTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<bool> TryCreateAsync(Guid owner, string kind, int freePlans)
    {
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        var guard = new OutingLimitGuard(ctx, SocialTestSeams.Limits(freePlans));
        if (await guard.RefusalUnderLockAsync(owner, kind, "A") is not null) return false;
        var trip = (kind == OutingKinds.Event ? TripBuilder.Event(owner, DateTime.UtcNow) : TripBuilder.Plan(owner, DateTime.UtcNow))
            .With(t => t.CityKey = FeedKit.NewCity()).Build();
        ctx.Trips.Add(trip);
        await ctx.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    [IntegrationFact]
    public async Task Twenty_parallel_plan_creates_at_three_open_end_with_exactly_four()
    {
        Guid owner;
        await using (var seed = CreateContext())
        {
            owner = (await BuddySeed.UsersAsync(seed, 1))[0];
            for (var i = 0; i < 3; i++) await FeedKit.PlanAsync(seed, owner, FeedKit.NewCity());
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => TryCreateAsync(owner, OutingKinds.Plan, 4))));
        Assert.Equal(1, results.Count(r => r));
        await using var read = CreateContext();
        Assert.Equal(4, await read.Trips.CountAsync(t => t.OwnerUserId == owner && t.Kind == OutingKinds.Plan && t.State == OutingStates.Active));
    }

    [IntegrationFact]
    public async Task Twenty_parallel_event_creates_end_with_exactly_the_event_limit()
    {
        Guid owner;
        await using (var seed = CreateContext()) owner = (await BuddySeed.UsersAsync(seed, 1))[0];
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => TryCreateAsync(owner, OutingKinds.Event, 4))));
        Assert.Equal(SocialTestSeams.SeekerLimitsOf(4).Events, results.Count(r => r));
    }
}

// The same races through OutingService.CreateAsync itself (head, replay, brake, limit guard, create cap, insert), N parallel
// calls each on its own context like N requests.
public class ScaleCreateRaceTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> OwnerAsync(int openPlans = 0)
    {
        await using var seed = CreateContext();
        var owner = (await BuddySeed.UsersAsync(seed, 1))[0];
        await SocialSeed.ProfileAsync(seed, owner);
        for (var i = 0; i < openPlans; i++) await OutingSeed.PlanAsync(seed, owner, OutingVisibilities.InviteOnly); // batch-loop: test seed
        return owner;
    }

    private Task<OutingResult<OutingPageDto>[]> ParallelAsync(Guid owner, ISeekerLimits limits,
        int n, Func<int, CreateTripRequest> body)
        => Task.WhenAll(Enumerable.Range(0, n).Select(i => Task.Run(() => OutingServiceKit.CreateAsync(Db, owner, limits, body(i)))));

    private async Task<int> OpenPlansAsync(Guid owner)
    {
        await using var read = CreateContext();
        return await read.Trips.CountAsync(t => t.OwnerUserId == owner && t.Kind == OutingKinds.Plan && t.State == OutingStates.Active);
    }

    // VR1-03: a retry of the same clientTripId while the first create is in its transaction answers the first plan.
    [IntegrationFact]
    public async Task Parallel_creates_with_one_clientTripId_at_limit_minus_one_all_answer_the_one_plan()
    {
        var owner = await OwnerAsync(openPlans: 3);
        var client = Guid.NewGuid();
        var results = await ParallelAsync(owner, SocialTestSeams.Limits(4), 8, _ => OutingServiceKit.Plan(OutingVisibilities.WirePrivate, client));

        Assert.All(results, r => Assert.True(r.Ok, r.ErrorType));
        Assert.Single(results.Select(r => r.Value!.TripId).Distinct());
        Assert.Equal(1, results.Count(r => r.Created));
        Assert.Equal(4, await OpenPlansAsync(owner));
    }

    private async Task<Guid> NewAccountAsync()
    {
        var owner = await OwnerAsync();
        await using var ctx = CreateContext();
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Users" SET "CreatedAt" = now() - interval '5 minutes' WHERE "Id" = {owner}""");
        if (!await ctx.Districts.AnyAsync(d => d.Id == EventDistrictFakes.NainitalDistrict))
        {
            ctx.Districts.Add(new District
            {
                Id = EventDistrictFakes.NainitalDistrict, Name = "Nainital fake", StateName = "Test", IsActive = false, CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        return owner;
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_account_gets_one_public_plan_and_one_public_event(bool plus)
    {
        var owner = await NewAccountAsync();
        var results = await ParallelAsync(owner, SocialTestSeams.Limits(plus ? 10 : 2, plus), 6,
            i => i % 2 == 0 ? OutingServiceKit.Plan(OutingVisibilities.WirePublic) : OutingServiceKit.Event(OutingVisibilities.WirePublic));

        Assert.Equal(2, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(SocialErrorTypes.SocialOnHold, r.ErrorType));
        await using var read = CreateContext();
        var kinds = await read.Trips.Where(t => t.OwnerUserId == owner && t.Visibility == OutingVisibilities.Public).Select(t => t.Kind).ToListAsync();
        Assert.Equal(new[] { OutingKinds.Event, OutingKinds.Plan }, kinds.Order());
    }

    [IntegrationTheory]
    [InlineData(false, OutingKinds.Plan)]
    [InlineData(true, OutingKinds.Plan)]
    [InlineData(false, OutingKinds.Event)]
    [InlineData(true, OutingKinds.Event)]
    public async Task A_deleted_public_outing_still_counts_for_its_own_kind_only(bool plus, string kind)
    {
        var owner = await NewAccountAsync();
        var limits = SocialTestSeams.Limits(plus ? 10 : 2, plus);
        CreateTripRequest Body(string k) => k == OutingKinds.Plan
            ? OutingServiceKit.Plan(OutingVisibilities.WirePublic)
            : OutingServiceKit.Event(OutingVisibilities.WirePublic);

        var first = await OutingServiceKit.CreateAsync(Db, owner, limits, Body(kind));
        Assert.True(first.Ok, first.ErrorType);
        await using (var ctx = CreateContext())
        {
            var deleted = await OutingServiceKit.Service(ctx, limits).DeleteAsync(owner, first.Value!.TripId);
            Assert.True(deleted.Ok, deleted.ErrorType);
        }

        Assert.Equal(SocialErrorTypes.SocialOnHold, (await OutingServiceKit.CreateAsync(Db, owner, limits, Body(kind))).ErrorType);
        var other = await OutingServiceKit.CreateAsync(Db, owner, limits, Body(kind == OutingKinds.Plan ? OutingKinds.Event : OutingKinds.Plan));
        Assert.True(other.Ok, other.ErrorType);
    }

    // VR1-04: an account minutes old gets one public outing of a kind however many creates arrive at once.
    [IntegrationFact]
    public async Task Parallel_public_creates_of_a_new_account_end_with_one_public_outing()
    {
        var owner = await NewAccountAsync();
        var results = await ParallelAsync(owner, SocialTestSeams.Limits(10, plus: true), 4, _ => OutingServiceKit.Plan(OutingVisibilities.WirePublic));

        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(SocialErrorTypes.SocialOnHold, r.ErrorType));
        await using var read = CreateContext();
        Assert.Equal(1, await read.Trips.CountAsync(t => t.OwnerUserId == owner && t.Visibility == OutingVisibilities.Public));
    }

    [IntegrationFact]
    public async Task Parallel_creates_at_three_open_of_four_end_with_exactly_four()
    {
        var owner = await OwnerAsync(openPlans: 3);
        var results = await ParallelAsync(owner, SocialTestSeams.Limits(4), 10, _ => OutingServiceKit.Plan(OutingVisibilities.WirePrivate));

        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(SocialErrorTypes.PlanLimitReached, r.ErrorType));
        Assert.Equal(4, await OpenPlansAsync(owner));
    }

    [IntegrationFact]
    public async Task Parallel_creates_under_a_high_limit_stop_at_the_daily_create_cap()
    {
        var owner = await OwnerAsync();
        var results = await ParallelAsync(owner, SocialTestSeams.Limits(20, plus: true), 10, _ => OutingServiceKit.Plan(OutingVisibilities.WirePrivate));

        Assert.Equal(OutingLimits.CreatesPerDay, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(SocialErrorTypes.CreateLimit, r.ErrorType));
        Assert.Equal(OutingLimits.CreatesPerDay, await OpenPlansAsync(owner));
    }
}

public class ScalePlanSeatRaceTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<int?> TakeAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        var taken = await new OutingSeats(ctx).TakeAsync(trip);
        await tx.CommitAsync();
        return taken;
    }

    private async Task<int?> GiveBackAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        var left = await new OutingSeats(ctx).GiveBackAsync(trip);
        await tx.CommitAsync();
        return left;
    }

    private async Task<Guid> TripAsync(short seats)
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = TripBuilder.Plan(owner, DateTime.UtcNow).WithSeats(seats).With(t => t.CityKey = FeedKit.NewCity()).Build();
        ctx.Trips.Add(trip);
        await ctx.SaveChangesAsync();
        return trip.Id;
    }

    [IntegrationFact]
    public async Task Two_hundred_parallel_takes_fill_exactly_the_seats()
    {
        var trip = await TripAsync(5);
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => TakeAsync(trip))));
        Assert.Equal(5, results.Count(r => r is not null));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, results.Where(r => r is not null).Select(r => r!.Value).Order());
        await using var read = CreateContext();
        Assert.Equal(5, (await read.Trips.SingleAsync(t => t.Id == trip)).MemberCount);
    }

    [IntegrationFact]
    public async Task A_take_and_give_back_storm_stays_inside_zero_and_seats()
    {
        var trip = await TripAsync(10);
        var takes = 0;
        var gives = 0;
        await Task.WhenAll(Enumerable.Range(0, 300).Select(i => Task.Run(async () =>
        {
            if (i % 3 == 2)
            {
                if (await GiveBackAsync(trip) is not null) Interlocked.Increment(ref gives);
            }
            else if (await TakeAsync(trip) is not null) Interlocked.Increment(ref takes);
        })));
        await using var read = CreateContext();
        var count = (await read.Trips.SingleAsync(t => t.Id == trip)).MemberCount;
        Assert.Equal(takes - gives, count);
        Assert.InRange(count, 0, 10);
    }

    [IntegrationFact]
    public async Task A_direct_update_above_seats_fails_on_the_check()
    {
        var trip = await TripAsync(2);
        await using var ctx = CreateContext();
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "MemberCount" = 3 WHERE "Id" = {trip}"""));
        Assert.Equal("23514", ex.SqlState);
    }
}
