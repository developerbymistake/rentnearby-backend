using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Outings.Limits;

// R-M17 / R-M10: ONE entitlement statement per request on every path that needs limits (the scoped memo), the counts are
// ONE statement, and a head already read by GET /social/me costs nothing more. Needs RENTNEARBY_TEST_DB (PostGIS);
// WRITTEN, NOT RUN on the build machine.
public class EntitlementStatementCountTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private sealed record Counting(
        ApplicationDbContext Ctx, QueryCounter Counter, SeekerLimitsService Limits, OutingLimitFacts Facts, OutingLimitGuard Guard,
        OutingLockReconcile Reconcile);

    private Counting BuildCounting()
    {
        var ctx = Db.CreateCountingContext(out var counter);
        var inputs = new SeekerPlanInputs(new FixedPlanCatalog(Catalog()), new FixedPaymentFeature(PaymentFeatureStates.On()));
        var facts = new OutingLimitFacts(ctx, inputs, TimeProvider.System);
        var limits = new SeekerLimitsService(facts, inputs);
        var reconcile = new OutingLockReconcile(ctx, limits, new RecordingLiveHints(), new NoticeWriter(ctx), NullLogger<OutingLockReconcile>.Instance);
        return new Counting(ctx, counter, limits, facts, new OutingLimitGuard(ctx, limits), reconcile);
    }

    [IntegrationFact]
    public async Task Limits_are_one_statement_however_often_a_request_asks()
    {
        var me = await SeekerAsync();
        await BuyPlusAsync(me);
        var k = BuildCounting();
        await using var ctx = k.Ctx;

        var first = await k.Limits.GetAsync(me);
        Assert.Equal(1, k.Counter.Count);
        Assert.Equal(first, await k.Limits.GetAsync(me));
        Assert.True((await k.Limits.GetLockLimitsAsync(me)).IsPlus);
        Assert.Equal(1, k.Counter.Count);
    }

    // GET /social/me: statement 1 (head), statement 2 (counts); the limits come from the head with no SQL.
    [IntegrationFact]
    public async Task Social_me_shape_is_two_statements_for_head_counts_and_limits()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 3);
        var k = BuildCounting();
        await using var ctx = k.Ctx;

        var head = await k.Facts.HeadAsync(me);
        var counts = await k.Facts.CountsAsync(me);
        var limits = k.Limits.ComputeFrom(head!);
        Assert.Equal(2, k.Counter.Count);
        Assert.Equal((4, 3), (limits.Plans, counts.OpenPlans));
        Assert.False(OutingLockRules.Drifted(counts, limits));

        // A later limits read of the same request (the write gate, a guard outside a lock) reuses the head.
        await k.Limits.GetAsync(me);
        await k.Limits.GetLockLimitsAsync(me);
        Assert.Equal(2, k.Counter.Count);
    }

    // Create: the head (read again after the lock) and the counts. The advisory lock is not counted.
    [IntegrationFact]
    public async Task Create_guard_is_two_statements()
    {
        var me = await SeekerAsync();
        var k = BuildCounting();
        await using var ctx = k.Ctx;
        await using var tx = await ctx.Database.BeginTransactionAsync();
        Assert.Null(await k.Guard.RefusalUnderLockAsync(me, P, JoinGenders.Anyone));
        Assert.Equal(2, k.Counter.Count);
        Assert.All(k.Counter.Commands, sql => Assert.DoesNotContain("FOR UPDATE", sql.Replace("FOR NO KEY UPDATE", string.Empty)));
    }

    // The lazy ensure without drift: the head and the rows. No lock, no write.
    [IntegrationFact]
    public async Task Ensure_without_drift_reads_twice_and_writes_nothing()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, E, 2);
        var k = BuildCounting();
        await using var ctx = k.Ctx;
        await k.Reconcile.EnsureAsync(me);
        Assert.Equal(2, k.Counter.Count);
        Assert.DoesNotContain(k.Counter.Commands, sql => sql.Contains("UPDATE", StringComparison.Ordinal));

        await k.Limits.GetAsync(me);
        Assert.Equal(2, k.Counter.Count);
    }

    // Both reads stay on their index: no sequential scan of Trips for an owner with rows.
    [IntegrationFact]
    public async Task Counts_and_sweep_statements_do_not_scan_the_whole_trips_table()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 5);
        await using (var lockCtx = CreateContext()) await Build(lockCtx).Reconcile.EnsureChangedAsync(me);

        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off");

        async Task<string> PlanOfAsync(string sql, params NpgsqlParameter[] args)
        {
            await using var command = ctx.Database.GetDbConnection().CreateCommand();
            command.Transaction = ctx.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "EXPLAIN " + sql;
            command.Parameters.AddRange(args);
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
            return string.Join('\n', lines);
        }

        var counts = await PlanOfAsync(OutingLimitFacts.CountsSql, SocialSql.Uuid("me", me));
        Assert.Contains("ix_trips_owner_active", counts);
        Assert.DoesNotContain("Seq Scan on \"Trips\"", counts);

        var holders = await PlanOfAsync(OutingLockReconcile.LockedOwnersSql, SocialSql.Uuid("after", Guid.Empty), SocialSql.Int("take", 2000));
        Assert.Contains("ix_trips_locked_owner", holders);
        Assert.DoesNotContain("Seq Scan on \"Trips\"", holders);
    }

    // The create head, the create cap, the brake re-read and the account-deletion read reach Trips by OwnerUserId
    // (ix_trips_owner_created and the other owner-first indexes), never by a scan of the whole table.
    [IntegrationFact]
    public async Task Create_and_deletion_reads_of_one_owner_use_an_owner_index()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 5);

        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off");

        async Task<string> PlanOfAsync(string sql, params NpgsqlParameter[] args)
        {
            await using var command = ctx.Database.GetDbConnection().CreateCommand();
            command.Transaction = ctx.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "EXPLAIN " + sql;
            command.Parameters.AddRange(args);
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
            return string.Join('\n', lines);
        }

        static void OnOwnerIndex(string plan)
        {
            Assert.DoesNotContain("Seq Scan on \"Trips\"", plan);
            Assert.Matches("Index (Only )?Scan (Backward )?using ix_trips_owner", plan);
            Assert.Contains(plan.Split('\n'), line => line.Contains("Index Cond") && line.Contains("\"OwnerUserId\""));
        }

        OnOwnerIndex(await PlanOfAsync(OutingService.CreatesSql, SocialSql.Uuid("me", me), SocialSql.Text("kind", P)));
        OnOwnerIndex(await PlanOfAsync(OutingService.PublicCreatedSql, SocialSql.Uuid("me", me), SocialSql.Text("kind", P)));
        OnOwnerIndex(await PlanOfAsync(OutingService.HeadSql, SocialSql.Uuid("me", me)));
        OnOwnerIndex(await PlanOfAsync(OutingDeletionParticipant.OwnedSql, SocialSql.Uuid("me", me)));
    }
}
