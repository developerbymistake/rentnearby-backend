using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Middleware;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Core;

// Complete and the sweep retry a deadlock once; the places write waits 1 s at most for the trip row; the requested tab lists
// the caller's Waiting join requests. Needs RENTNEARBY_TEST_DB (PostGIS).
public class OutingRound1FixTests(TestDatabase db) : IntegrationTestBase(db)
{
    private const string CounterWrite = "SET \"CompletedTripsCount\"";

    private async Task<Guid> PersonAsync()
    {
        await using var seed = CreateContext();
        var id = (await BuddySeed.UsersAsync(seed, 1))[0];
        await SocialSeed.ProfileAsync(seed, id);
        return id;
    }

    [IntegrationFact]
    public async Task Complete_retries_a_deadlock_once_and_counts_the_trip_once()
    {
        var owner = await PersonAsync();
        Guid trip;
        await using (var seed = CreateContext()) trip = await OutingSeed.PlanAsync(seed, owner, startInDays: 0);

        var deadlock = new DeadlockOnceInterceptor(CounterWrite);
        await using var ctx = DeadlockOnceInterceptor.Context(Db, deadlock);
        var answer = await OutingServiceKit.Service(ctx, SocialTestSeams.Limits(10, plus: true)).CompleteAsync(owner, trip);

        Assert.True(answer.Ok, answer.ErrorType);
        Assert.Equal(OutingWireStatuses.Completed, answer.Value!.Status);
        Assert.Equal(1, deadlock.Fired);
        await using var read = CreateContext();
        Assert.Equal(1, await read.Users.Where(u => u.Id == owner).Select(u => u.CompletedTripsCount).SingleAsync());
    }

    [IntegrationFact]
    public async Task Completion_sweep_retries_a_deadlock_once()
    {
        var owner = await PersonAsync();
        Guid ended;
        await using (var seed = CreateContext())
        {
            ended = await OutingSeed.PlanAsync(seed, owner);
            await seed.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "EndsAt" = now() - interval '1 minute' WHERE "Id" = {ended}""");
        }

        var deadlock = new DeadlockOnceInterceptor(CounterWrite);
        await using var ctx = DeadlockOnceInterceptor.Context(Db, deadlock);
        var done = await OutingCompletionSweep.RunBatchWithRetryAsync(ctx, NullLogger.Instance, CancellationToken.None);

        Assert.Contains(ended, done);
        Assert.Equal(1, deadlock.Fired);
        await using var read = CreateContext();
        Assert.Equal(OutingStates.Completed, await read.Trips.Where(t => t.Id == ended).Select(t => t.State).SingleAsync());
    }

    private sealed class NoSpots : ITripSpotCache
    {
        public Task<CachedCitySpots?> GetAsync(long cityKey, CancellationToken ct = default) => Task.FromResult<CachedCitySpots?>(null);
        public Task InvalidateAsync(long cityKey) => Task.CompletedTask;
    }

    [IntegrationFact]
    public async Task Places_put_on_a_held_trip_row_gives_up_after_the_lock_timeout_as_a_429()
    {
        var owner = await PersonAsync();
        Guid trip;
        await using (var seed = CreateContext()) trip = await OutingSeed.PlanAsync(seed, owner);

        await using var holder = CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Trips" WHERE "Id" = {trip} FOR NO KEY UPDATE""");

        await using var ctx = CreateContext();
        var places = new OutingPlacesService(ctx, new OutingAccessGate(ctx), new OutingPlacesReader(ctx), new NoSpots(),
            SocialTestSeams.Limits(10, plus: true), new RecordingLiveHints(), TimeProvider.System, NullLogger<OutingPlacesService>.Instance);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => places.PutAsync(owner, trip, new PutPlacesRequest { Version = 0, Places = [] }));

        Assert.True(LockTimeoutMiddleware.IsLockTimeout(ex), ex.ToString());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        await held.RollbackAsync();
    }

    [IntegrationFact]
    public async Task Requested_tab_lists_my_waiting_requests_newest_first_keyset_paged()
    {
        var owner = await PersonAsync();
        var me = await PersonAsync();
        Guid older, newer, closed;
        await using (var seed = CreateContext())
        {
            older = await OutingSeed.PlanAsync(seed, owner);
            newer = await OutingSeed.PlanAsync(seed, owner);
            closed = await OutingSeed.PlanAsync(seed, owner);
            await OutingSeed.JoinRequestAsync(seed, older, owner, me);
            await OutingSeed.JoinRequestAsync(seed, newer, owner, me);
            await OutingSeed.JoinRequestAsync(seed, closed, owner, me);
            await seed.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "TripJoinRequests" SET "Status" = {JoinRequestStatuses.Closed}, "EndedAt" = now() WHERE "TripId" = {closed}""");
        }

        await using var ctx = CreateContext();
        var reader = new OutingReader(ctx, SocialTestSeams.Limits(10, plus: true), new ConfigurationBuilder().Build(), TimeProvider.System);
        var first = (await reader.MineAsync(me, OutingMineTabs.Requested, null, null, 1))!;
        Assert.Equal(newer, Assert.Single(first.Items).TripId);
        Assert.Equal(OutingMyStates.Requested, first.Items[0].MyState);
        Assert.Null(first.Items[0].Locked);
        Assert.NotNull(first.NextCursor);

        var second = (await reader.MineAsync(me, OutingMineTabs.Requested, null, first.NextCursor, 1))!;
        Assert.Equal(older, Assert.Single(second.Items).TripId);
        Assert.Null(second.NextCursor);
        Assert.Empty((await reader.MineAsync(owner, OutingMineTabs.Requested, null, null, 20))!.Items);

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off");
        await using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.Transaction = ctx.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "EXPLAIN " + OutingReader.RequestedFirstSql;
        command.Parameters.AddRange(new[]
        {
            OutingParams.Uuid("me", me), OutingParams.Int("take", 21), OutingParams.Text("kind", string.Empty),
        });
        var lines = new List<string>();
        await using (var plan = await command.ExecuteReaderAsync())
            while (await plan.ReadAsync()) lines.Add(plan.GetString(0));
        var text = string.Join('\n', lines);
        Assert.Contains("ix_tripjoinrequests_requester", text);
        Assert.DoesNotContain("Seq Scan on \"TripJoinRequests\"", text);
    }

    // SEC2-3: the Requested tab lists only outings whose page the requester may still open.
    [IntegrationFact]
    public async Task Requested_tab_drops_an_outing_the_page_hides_member_block_and_paused_owner()
    {
        var owner = await PersonAsync();
        var pausedOwner = await PersonAsync();
        var member = await PersonAsync();
        var me = await PersonAsync();
        Guid open, blockedByMember, ownerPaused;
        await using (var seed = CreateContext())
        {
            open = await OutingSeed.PlanAsync(seed, owner);
            blockedByMember = await OutingSeed.PlanAsync(seed, owner);
            ownerPaused = await OutingSeed.PlanAsync(seed, pausedOwner);
            await BuddySeed.MembersAsync(seed, blockedByMember, owner, [member]);
            await OutingSeed.SyncMemberCountAsync(seed, blockedByMember);
            await OutingSeed.JoinRequestAsync(seed, open, owner, me);
            await OutingSeed.JoinRequestAsync(seed, blockedByMember, owner, me);
            await OutingSeed.JoinRequestAsync(seed, ownerPaused, pausedOwner, me);
            seed.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = member, BlockedId = me, CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Users" SET "IsActive" = false WHERE "Id" = {pausedOwner}""");
        }

        await using var ctx = CreateContext();
        var reader = new OutingReader(ctx, SocialTestSeams.Limits(10, plus: true), new ConfigurationBuilder().Build(), TimeProvider.System);
        Assert.Null(await reader.PageAsync(me, blockedByMember));
        Assert.Null(await reader.PageAsync(me, ownerPaused));
        Assert.NotNull(await reader.PageAsync(me, open));

        var tab = (await reader.MineAsync(me, OutingMineTabs.Requested, null, null, 20))!;
        Assert.Equal(open, Assert.Single(tab.Items).TripId);
    }
}
