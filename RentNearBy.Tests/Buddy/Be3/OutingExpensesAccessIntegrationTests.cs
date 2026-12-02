using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Buddy.Be3;

// C-1: the kept expenses feature opens on the Trips table of the ONE InitialCreate (State, no Status / DayCount / SpotCount).
// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class OutingExpensesAccessIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid Trip, Guid Owner, Guid Member)> PlanWithMemberAsync(int days)
    {
        await using var ctx = CreateContext();
        var people = await BuddySeed.UsersAsync(ctx, 2);
        var trip = await BuddySeed.TripAsync(ctx, people[0], days: days);
        await BuddySeed.MembersAsync(ctx, trip, people[0], [people[1]]);
        await BuddySeed.ExpensesAsync(ctx, trip, people[0], 2, people, days: days);
        await new TripLedger(ctx, NullLogger<TripLedger>.Instance).RefreshStateAsync(trip, people, null);
        return (trip, people[0], people[1]);
    }

    [IntegrationFact]
    public async Task Member_opens_the_expenses_balances_and_summary_of_an_outing()
    {
        var (trip, owner, member) = await PlanWithMemberAsync(days: 3);
        await using var ctx = CreateContext();
        var access = new TripAccess(ctx);

        var info = await access.GetAsync(trip, member);
        Assert.NotNull(info);
        Assert.Equal(TripAccessLevel.Viewer, info!.Level);
        Assert.Equal(OutingStates.Active, info.State);
        Assert.Equal(owner, info.OwnerUserId);
        Assert.Equal(3, info.DayCount);

        var list = await new TripExpenseReader(ctx, access, new TripExpenseSuggestions(ctx), TimeProvider.System).ListAsync(trip, member, null, 100);
        Assert.True(list.IsOk, list.Error);
        Assert.Equal(3, list.Value!.DayCount);
        Assert.Equal(2, list.Value.Totals!.ExpenseCount);

        var ledger = new TripLedger(ctx, NullLogger<TripLedger>.Instance);
        var balances = await new TripBalanceReader(ctx, access, ledger, TimeProvider.System).BalancesAsync(trip, member);
        Assert.True(balances.IsOk, balances.Error);
        var summary = await new TripBalanceReader(ctx, access, ledger, TimeProvider.System).SummaryAsync(trip, member);
        Assert.True(summary.IsOk, summary.Error);

        await new TripMoneyGuard(ctx, access, ledger).GetOpenPaymentsAsync(trip);
    }

    [IntegrationFact]
    public async Task Owner_of_an_event_sees_one_day()
    {
        Guid trip, owner;
        await using (var seed = CreateContext())
        {
            owner = (await BuddySeed.UsersAsync(seed, 1))[0];
            trip = await OutingSeed.EventAsync(seed, owner);
        }
        await using var ctx = CreateContext();
        var info = await new TripAccess(ctx).GetAsync(trip, owner);
        Assert.NotNull(info);
        Assert.Equal(TripAccessLevel.Owner, info!.Level);
        Assert.Equal(1, info.DayCount);
    }

    [IntegrationFact]
    public async Task A_deleted_plan_is_not_found_for_its_owner()
    {
        Guid trip, owner;
        await using (var seed = CreateContext())
        {
            owner = (await BuddySeed.UsersAsync(seed, 1))[0];
            trip = await BuddySeed.TripAsync(seed, owner);
            await seed.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, OutingStates.Deleted)
                .SetProperty(t => t.DeletedAt, DateTime.UtcNow));
        }
        await using var ctx = CreateContext();
        var access = new TripAccess(ctx);
        Assert.Null(await access.GetAsync(trip, owner));
        var list = await new TripExpenseReader(ctx, access, new TripExpenseSuggestions(ctx), TimeProvider.System).ListAsync(trip, owner, null, 100);
        Assert.Equal(BuddyErrorTypes.TripNotFound, list.Error);
    }
}

// The day count of the expense pages comes from the dates (start to leaving day, both counted); a rough plan has none.
public class TripExpenseDayCountTests
{
    [Fact]
    public void DayCount_is_derived_from_the_dates()
    {
        var start = new DateOnly(2026, 5, 16);
        Assert.Equal(7, TripExpenseRules.DayCount(start, start.AddDays(6)));
        Assert.Equal(1, TripExpenseRules.DayCount(start, start));
        Assert.Equal(0, TripExpenseRules.DayCount(null, null));
        Assert.Equal(0, TripExpenseRules.DayCount(start, null));
        Assert.Equal(1, TripExpenseRules.MaxDay(TripExpenseRules.DayCount(null, null)));
    }
}
