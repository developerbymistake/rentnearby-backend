using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Outings.Limits;

// 04 section 11 rows 46-49 on a real database: each call runs on its own context, as two phones or two workers would.
// The invariant after EVERY transition: open <= limit. Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class OutingLockRaceIntegrationTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private static int FreeOf(string kind) => kind == E ? 2 : 4;

    // The real expiry unit: the row and its effects in ONE transaction under the owner lock.
    private async Task ExpireInOneTransactionAsync(Guid user, Guid planRow)
    {
        await using var ctx = CreateContext();
        var kit = Build(ctx);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await kit.Slots.LockOwnerAsync(user);
        var now = DateTime.UtcNow;
        await ctx.UserPlans.Where(u => u.Id == planRow && u.Status == UserPlanStatuses.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserPlanStatuses.Expired).SetProperty(u => u.UpdatedAt, now));
        await kit.Slots.ExpireEffectsAsync(user, PlanFeatures.Seeker);
        await tx.CommitAsync();
        await kit.Reconcile.AfterCommitAsync();
    }

    // Row 46.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Two_creates_at_limit_minus_one_give_exactly_one_created(string kind)
    {
        for (var round = 0; round < 5; round++)
        {
            var me = await SeekerAsync();
            await SeedAsync(me, kind, FreeOf(kind) - 1);
            var results = await Task.WhenAll(CreateAsync(me, kind), CreateAsync(me, kind));
            Assert.Single(results, r => r is null);
            Assert.Single(results, r => r is not null);
            Assert.Equal((FreeOf(kind), 0), await CountAsync(me, kind));
        }
    }

    [IntegrationFact]
    public async Task Eight_creates_at_once_never_pass_the_limit()
    {
        var me = await SeekerAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => CreateAsync(me, P)));
        Assert.Equal(4, results.Count(r => r is null));
        Assert.Equal((4, 0), await CountAsync(me, P));
    }

    // Row 47, both orders: the create wins the owner lock (paid numbers, then the expiry locks the oldest), or the expiry wins
    // (the create reads the Free numbers and is refused). Never five open.
    [IntegrationTheory]
    [InlineData(P)]
    [InlineData(E)]
    public async Task Create_racing_an_expiry_never_leaves_more_than_the_free_limit_open(string kind)
    {
        for (var round = 0; round < 6; round++)
        {
            var me = await SeekerAsync();
            var row = await BuyPlusAsync(me);
            await SeedAsync(me, kind, FreeOf(kind));

            var create = CreateAsync(me, kind);
            var expire = ExpireInOneTransactionAsync(me, row);
            if (round % 2 == 0) await Task.WhenAll(create, expire);
            else await Task.WhenAll(expire, create);

            var (open, locked) = await CountAsync(me, kind);
            Assert.Equal(FreeOf(kind), open);
            Assert.Equal(create.Result is null ? 1 : 0, locked);
        }
    }

    [IntegrationFact]
    public async Task Create_after_a_committed_expiry_is_refused_and_before_it_is_locked_away()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 4);
        Assert.Null(await CreateAsync(me, P));
        await ExpireInOneTransactionAsync(me, row);
        Assert.Equal((4, 1), await CountAsync(me, P));
        Assert.Equal(SocialErrorTypes.PlanLimitReached, (await CreateAsync(me, P))!.ErrorType);
    }

    // Row 48: two notifications for one token: both run the effects, the second finds nothing; one notice row.
    [IntegrationFact]
    public async Task Two_expiry_effects_at_once_lock_once()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 7);
        await SeedAsync(me, E, 4);

        await Task.WhenAll(ExpireInOneTransactionAsync(me, row), ExpireInOneTransactionAsync(me, row), ExpireEffectsAsync(me));
        Assert.Equal((4, 3), await CountAsync(me, P));
        Assert.Equal((2, 2), await CountAsync(me, E));
        await using var ctx = CreateContext();
        var notice = await ctx.Set<UserNotice>().AsNoTracking().SingleAsync(n => n.UserId == me && n.Kind == NoticeKinds.PlanLimitsChanged);
        Assert.Equal(5, notice.Amount);
    }

    [IntegrationFact]
    public async Task Grant_and_expiry_effects_at_once_end_in_the_state_of_the_rows()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SeedAsync(me, P, 7);
        await ExpireInOneTransactionAsync(me, row);
        await BuyPlusAsync(me);

        await Task.WhenAll(GrantEffectsAsync(me), ExpireEffectsAsync(me), GrantEffectsAsync(me));
        Assert.Equal((7, 0), await CountAsync(me, P));
    }

    // Row 49: a path that holds a Trips row and then waits for the Users row collides with the reconcile (Users, then Trips).
    // Postgres aborts one side (40P01); the next run leaves the correct state.
    [IntegrationFact]
    public async Task Forced_deadlock_aborts_one_side_and_the_next_run_is_correct()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        var ids = await SeedAsync(me, P, 6);
        await SetPlanAsync(row, UserPlanStatuses.Expired);

        var tripHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<bool> OtherPathAsync()
        {
            await using var ctx = CreateContext();
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Trips" WHERE "Id" = {ids[0]} FOR NO KEY UPDATE""");
            tripHeld.SetResult();
            await userHeld.Task;
            try
            {
                await ctx.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {me} FOR NO KEY UPDATE""");
                await tx.CommitAsync();
                return true;
            }
            catch (Exception ex) when (ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                return false;
            }
        }

        async Task<bool> ReconcileAsync()
        {
            await using var ctx = CreateContext();
            var kit = Build(ctx);
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await tripHeld.Task;
            await kit.Slots.LockOwnerAsync(me);
            userHeld.SetResult();
            try
            {
                await kit.Slots.ExpireEffectsAsync(me, PlanFeatures.Seeker);
                await tx.CommitAsync();
                return true;
            }
            catch (Exception ex) when (ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                return false;
            }
        }

        var results = await Task.WhenAll(OtherPathAsync(), ReconcileAsync());
        Assert.Contains(true, results);

        await ExpireEffectsAsync(me);
        Assert.Equal((4, 2), await CountAsync(me, P));
        Assert.Equal(0, await ExpireEffectsAsync(me));
    }

    // ScalePlanLimitRace: many owners, mixed transitions at once; no owner ends above his limit with open rows.
    [IntegrationFact]
    public async Task Mixed_transitions_of_many_owners_never_break_the_invariant()
    {
        var owners = new List<(Guid User, Guid Row)>();
        for (var i = 0; i < 12; i++)
        {
            var user = await SeekerAsync();
            var row = await BuyPlusAsync(user);
            await SeedAsync(user, P, 3 + i % 5);
            await SeedAsync(user, E, 1 + i % 4, i % 3 == 0 ? JoinGenders.Women : JoinGenders.Anyone);
            owners.Add((user, row));
        }

        var work = new List<Task>();
        foreach (var (user, row) in owners)
        {
            work.Add(ExpireInOneTransactionAsync(user, row));
            work.Add(CreateAsync(user, P));
            work.Add(CreateAsync(user, E));
            work.Add(ExpireEffectsAsync(user));
        }
        await Task.WhenAll(work);

        foreach (var (user, _) in owners)
        {
            var counts = await CountsAsync(user);
            Assert.True(counts.OpenPlans <= 4, $"plans {counts.OpenPlans}");
            Assert.True(counts.OpenEvents <= 2, $"events {counts.OpenEvents}");
            Assert.False(counts.HasOpenWomenOnly);
        }

        // Resubscribe everyone at once, twice each.
        foreach (var (user, _) in owners) await BuyPlusAsync(user);
        await Task.WhenAll(owners.SelectMany(o => new[] { GrantEffectsAsync(o.User), GrantEffectsAsync(o.User), CreateAsync(o.User, P) }));
        foreach (var (user, _) in owners)
        {
            var counts = await CountsAsync(user);
            Assert.True(counts.OpenPlans <= 10, $"plans {counts.OpenPlans}");
            Assert.True(counts.OpenEvents <= 6, $"events {counts.OpenEvents}");
        }
    }
}
