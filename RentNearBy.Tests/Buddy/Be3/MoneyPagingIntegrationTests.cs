using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Buddy.Be3;

// Needs RENTNEARBY_TEST_DB; skipped without it. Older payments and older expense versions page to the end.
public class MoneyPagingIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static TripBalanceReader Balances(ApplicationDbContext ctx)
        => new(ctx, new TripAccess(ctx), new TripLedger(ctx, NullLogger<TripLedger>.Instance), TimeProvider.System);

    private static ListPaging.Position After(string cursor, string list)
    {
        Assert.True(ListPaging.TryParse(cursor, list, out var after));
        return after!;
    }

    private static void AddPayment(ApplicationDbContext ctx, Guid trip, Guid from, Guid to, string state, DateTime at)
        => ctx.Set<TripPayment>().Add(new TripPayment
        {
            Id = Guid.NewGuid(), TripId = trip, FromUserId = from, ToUserId = to, Amount = 1, State = state, SaidPaidAt = at,
            SaidPaidByUserId = from, ReceivedAt = state == PaymentStates.Received ? at : null,
            ReceivedByUserId = state == PaymentStates.Received ? to : null, CreatedAt = at,
        });

    [IntegrationFact]
    public async Task The_balance_answer_keeps_a_waiting_row_and_the_older_received_rows_page_to_the_end()
    {
        await using var ctx = CreateContext();
        var people = await BuddySeed.UsersAsync(ctx, 3);
        var owner = people[0];
        var trip = await BuddySeed.TripAsync(ctx, owner);
        await BuddySeed.MembersAsync(ctx, trip, owner, people.Skip(1));
        var now = DateTime.UtcNow;
        var received = BuddyLimits.LedgerPaymentsMax + 45;
        for (var i = 0; i < received; i++) AddPayment(ctx, trip, people[1], owner, PaymentStates.Received, now.AddMinutes(-i));
        // The oldest row of all is the one still waiting for an answer.
        AddPayment(ctx, trip, people[2], owner, PaymentStates.SaidPaid, now.AddDays(-30));
        await ctx.SaveChangesAsync();

        var balances = (await Balances(ctx).BalancesAsync(trip, owner)).Value!;
        Assert.Contains(balances.Payments, p => p.State == PaymentStates.SaidPaid);
        var listed = balances.Payments.Where(p => p.State == PaymentStates.Received).Select(p => p.PaymentId!.Value).ToList();
        Assert.NotNull(balances.EarlierCursor);

        var seen = new List<Guid>(listed);
        var cursor = balances.EarlierCursor;
        for (var page = 0; page < 10 && cursor != null; page++)
        {
            var older = (await Balances(ctx).EarlierAsync(trip, owner, After(cursor, TripBalanceReader.EarlierScope(trip)))).Value!;
            Assert.True(older.Items.Count <= ListPaging.PageSize);
            seen.AddRange(older.Items.Select(p => p.PaymentId!.Value));
            cursor = older.NextCursor;
        }
        Assert.Equal(received, seen.Count);
        Assert.Equal(received, seen.Distinct().Count());
    }

    [IntegrationFact]
    public async Task Expense_history_pages_to_the_end_and_belongs_to_its_trip()
    {
        await using var ctx = CreateContext();
        var people = await BuddySeed.UsersAsync(ctx, 2);
        var owner = people[0];
        var trip = await BuddySeed.TripAsync(ctx, owner);
        await BuddySeed.MembersAsync(ctx, trip, owner, people.Skip(1));
        var expense = (await BuddySeed.ExpensesAsync(ctx, trip, owner, 1, people))[0];
        for (var v = 1; v <= 45; v++)
            ctx.Set<TripExpenseRevision>().Add(new TripExpenseRevision
            {
                ExpenseId = expense, TripId = trip, Version = v, OpId = Guid.NewGuid(), ActorUserId = owner, Kind = "Edited",
                ChangesJson = "[]", SharesAfterJson = "[]", AmountAfter = v, CreatedAt = DateTime.UtcNow,
            });
        await ctx.SaveChangesAsync();
        var reader = new TripExpenseReader(ctx, new TripAccess(ctx), new TripExpenseSuggestions(ctx), TimeProvider.System);

        var detail = (await reader.DetailAsync(trip, expense, owner)).Value!;
        var versions = detail.History.Select(h => h.Version).ToList();
        var cursor = detail.HistoryNextCursor;
        while (cursor != null)
        {
            var page = (await reader.HistoryAsync(trip, expense, owner, After(cursor, TripExpenseReader.HistoryScope(trip, expense)))).Value!;
            versions.AddRange(page.Items.Select(h => h.Version));
            Assert.NotEmpty(page.People);
            cursor = page.NextCursor;
        }
        Assert.Equal(Enumerable.Range(1, 45).Reverse(), versions);

        // A member of another trip cannot read it by pairing ids.
        var other = await BuddySeed.TripAsync(ctx, people[1]);
        Assert.Equal(BuddyErrorTypes.ExpenseNotFound, (await reader.HistoryAsync(other, expense, people[1], null)).Error);
    }
}
