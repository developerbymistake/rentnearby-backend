using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Limits;

// VR1-06 / VR1-08: the drift repair of GET /social/me never queues behind the plan pipeline and never fails its caller.
// The database tests need RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build machine.
public class OutingLockEnsureWaitTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private static PostgresException Pg(string sqlState) => new("conflict", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData(PostgresErrorCodes.LockNotAvailable)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public void A_lock_timeout_and_a_deadlock_are_the_states_the_repair_gives_way_to(string sqlState)
    {
        Assert.Equal(sqlState, OutingLockReconcile.LockSkipState(Pg(sqlState)));
        Assert.Equal(sqlState, OutingLockReconcile.LockSkipState(new DbUpdateException("wrapped", Pg(sqlState))));
        Assert.Equal(sqlState, OutingLockReconcile.LockSkipState(new InvalidOperationException("outer", new DbUpdateException("wrapped", Pg(sqlState)))));
    }

    [Fact]
    public void Any_other_failure_is_not_a_quiet_skip()
    {
        Assert.Null(OutingLockReconcile.LockSkipState(null));
        Assert.Null(OutingLockReconcile.LockSkipState(new InvalidOperationException("boom")));
        Assert.Null(OutingLockReconcile.LockSkipState(Pg(PostgresErrorCodes.UniqueViolation)));
        Assert.Null(OutingLockReconcile.LockSkipState(Pg(PostgresErrorCodes.SerializationFailure)));
    }

    [Fact]
    public void The_lock_timeout_is_one_second_and_the_first_statement_of_the_repair_transaction()
    {
        Assert.Equal("SET LOCAL lock_timeout = '1s'", OutingLockReconcile.LockTimeoutSql);

        var source = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Outings")
            .Single(f => f.Path.EndsWith("OutingLockReconcile.cs", StringComparison.Ordinal)).Text;
        var method = source.IndexOf("public async Task<bool> EnsureChangedAsync", StringComparison.Ordinal);
        var begin = source.IndexOf("BeginTransactionAsync(ct)", method, StringComparison.Ordinal);
        var firstStatement = source.IndexOf("ExecuteSqlRawAsync(", begin, StringComparison.Ordinal);
        Assert.True(method > 0 && begin > method && firstStatement > begin);
        Assert.StartsWith("ExecuteSqlRawAsync(LockTimeoutSql, ct)", source[firstStatement..]);
        Assert.True(source.IndexOf("ExecuteSqlRawAsync(LockOwnerSql", begin, StringComparison.Ordinal) > firstStatement);
    }

    // VR1-06: the plan pipeline holds the owner's Users row; the repair waits one second, skips, and the read goes on.
    [IntegrationFact]
    public async Task A_held_users_row_makes_the_repair_skip_after_the_lock_timeout_and_never_throw()
    {
        var me = await SeekerAsync();
        await SeedAsync(me, P, 6);

        await using (var holder = CreateContext())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {me} FOR NO KEY UPDATE""");

            await using var ctx = CreateContext();
            var kit = Build(ctx);
            var waited = Stopwatch.StartNew();
            Assert.False(await kit.Reconcile.EnsureChangedAsync(me));
            waited.Stop();

            Assert.InRange(waited.Elapsed, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(5));
            Assert.Null(ctx.Database.CurrentTransaction);
            Assert.Empty(kit.Hints.PlanChanged);
            Assert.Equal((6, 0), await CountAsync(me, P));

            // The same context serves the rest of the request.
            Assert.Equal(6, (await OutingLimitFacts.ReadCountsAsync(ctx, me)).OpenPlans);
            await held.RollbackAsync();
        }

        await using var later = CreateContext();
        Assert.True(await Build(later).Reconcile.EnsureChangedAsync(me));
        Assert.Equal((4, 2), await CountAsync(me, P));
    }

    // VR1-08: "complete" holds the Trips row and then writes Users; the repair holds Users and then writes Trips. The repair
    // is the side that gives way (lock timeout or 40P01), the other side commits, the next read repairs.
    [IntegrationFact]
    public async Task Crossing_the_complete_lock_order_the_repair_gives_way_and_the_other_side_commits()
    {
        var me = await SeekerAsync();
        var ids = await SeedAsync(me, P, 6);

        await using var other = CreateContext();
        await using var otherTx = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Trips" WHERE "Id" = {ids[0]} FOR NO KEY UPDATE""");

        await using var ctx = CreateContext();
        var repair = Build(ctx).Reconcile.EnsureChangedAsync(me);

        Assert.True(await UsersRowHeldAsync(me), "the repair never took the Users row");
        await other.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {me} FOR NO KEY UPDATE""");
        await otherTx.CommitAsync();

        Assert.False(await repair);
        Assert.Equal((6, 0), await CountAsync(me, P));

        await using var later = CreateContext();
        Assert.True(await Build(later).Reconcile.EnsureChangedAsync(me));
        Assert.Equal((4, 2), await CountAsync(me, P));
    }

    private async Task<bool> UsersRowHeldAsync(Guid user)
    {
        for (var i = 0; i < 80; i++)
        {
            await using var probe = CreateContext();
            await using var tx = await probe.Database.BeginTransactionAsync();
            try
            {
                await probe.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {user} FOR NO KEY UPDATE NOWAIT""");
            }
            catch (Exception ex) when (OutingLockReconcile.LockSkipState(ex) == PostgresErrorCodes.LockNotAvailable)
            {
                return true;
            }
            await tx.RollbackAsync();
            await Task.Delay(10);
        }
        return false;
    }
}
