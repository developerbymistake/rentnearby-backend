using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Core;

// Lane BE-1 against a real PostgreSQL + PostGIS (RENTNEARBY_TEST_DB); skipped without it.
public class OutingCoreIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class NoLimitGuard(OutingLimitRefusal? refusal = null) : IOutingLimitGuard
    {
        public int Calls;

        public Task<OutingLimitRefusal?> RefusalUnderLockAsync(Guid userId, string kind, string joinGender, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(refusal);
        }
    }

    private sealed class NoNotices : IOutingNotices
    {
        public int Calls;

        public Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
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

    private sealed record Harness(OutingService Service, OutingReader Reader, NoLimitGuard Guard, NoNotices Notices, RecordingLiveHints Hints);

    private static Harness Build(ApplicationDbContext ctx, NoLimitGuard? guard = null)
    {
        var seeker = SocialTestSeams.Limits(10, plus: true);
        var reader = new OutingReader(ctx, seeker, new ConfigurationBuilder().Build(), TimeProvider.System);
        var ac = SocialTestSeams.AfterCommit(ctx);
        var hints = new RecordingLiveHints();
        var notices = new NoNotices();
        guard ??= new NoLimitGuard();
        var service = new OutingService(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), EventDistrictFakes.Rule(),
            guard, SocialTestSeams.GroupChat(ctx, ac), notices, new NoticeWriter(ctx), new NoClosure(), new SavedJourneyRepository(ctx),
            hints, reader, seeker, TimeProvider.System, NullLogger<OutingService>.Instance, null!);
        return new Harness(service, reader, guard, notices, hints);
    }

    private async Task<(Guid Owner, List<Guid> Others)> PeopleAsync(ApplicationDbContext ctx, int others = 3, string gender = SocialGenders.Male)
    {
        var p = await BuddySeed.UsersAsync(ctx, others + 1);
        foreach (var id in p) await SocialSeed.ProfileAsync(ctx, id, gender); // batch-loop: test seed
        return (p[0], p.Skip(1).ToList());
    }

    private static CreateTripRequest PlanBody(string visibility = OutingVisibilities.WirePublic, Guid? client = null) => new()
    {
        ClientTripId = client ?? Guid.NewGuid(), Kind = OutingKinds.WirePlan, Title = "Nainital with friends", About = "Lake walk.",
        Seats = 6, JoinGender = JoinGenders.Anyone, Visibility = visibility, CityKey = FakeCityCatalog.Nainital,
        When = new WhenRequest
        {
            Mode = OutingDateModes.WireExact, StartDate = IstTime.TodayIst(DateTime.UtcNow).AddDays(10),
            EndDate = IstTime.TodayIst(DateTime.UtcNow).AddDays(12),
        },
    };

    [IntegrationFact]
    public async Task Create_plan_writes_one_row_one_room_and_replays_the_same_row()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var h = Build(ctx);
        var head = (await h.Service.HeadAsync(owner))!;
        var body = PlanBody(OutingVisibilities.WirePrivate);

        var first = await h.Service.CreateAsync(owner, head, body);
        Assert.True(first.Ok, first.ErrorType);
        Assert.True(first.Created);
        Assert.Equal(OutingMyStates.Owner, first.Value!.MyState);
        Assert.Equal("private", first.Value.Visibility);
        Assert.NotNull(first.Value.Member);

        var replay = await h.Service.CreateAsync(owner, head, body);
        Assert.True(replay.Ok);
        Assert.False(replay.Created);
        Assert.Equal(first.Value.TripId, replay.Value!.TripId);
        Assert.Equal(1, await ctx.Trips.CountAsync(t => t.OwnerUserId == owner));
        Assert.Equal(1, await ctx.Set<ChatRoom>().CountAsync(r => r.TripId == first.Value.TripId && r.Kind == ChatKinds.Trip));
        Assert.Equal(1, h.Guard.Calls);
        Assert.Contains(h.Hints.PlanChanged, x => x.Scope == OutingLive.Limits && x.TripId == null);
    }

    [IntegrationFact]
    public async Task Replay_with_another_body_is_refused()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var h = Build(ctx);
        var head = (await h.Service.HeadAsync(owner))!;
        var body = PlanBody();
        Assert.True((await h.Service.CreateAsync(owner, head, body)).Ok);
        body.Title = "Another title here";
        var again = await h.Service.CreateAsync(owner, head, body);
        Assert.Equal(SocialErrorTypes.InvalidPlan, again.ErrorType);
    }

    [IntegrationFact]
    public async Task Create_refusals_from_the_guard_and_the_gender_rule()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0, SocialGenders.Male);
        var refused = Build(ctx, new NoLimitGuard(new OutingLimitRefusal(SocialErrorTypes.PlanLimitReached, new LimitData { Kind = "plan", Limit = 4, Used = 4 })));
        var head = (await refused.Service.HeadAsync(owner))!;
        Assert.Equal(SocialErrorTypes.PlanLimitReached, (await refused.Service.CreateAsync(owner, head, PlanBody())).ErrorType);
        Assert.Equal(0, await ctx.Trips.CountAsync(t => t.OwnerUserId == owner));

        var women = PlanBody();
        women.JoinGender = JoinGenders.Women;
        var h = Build(ctx);
        var answer = await h.Service.CreateAsync(owner, head, women);
        Assert.Equal(SocialErrorTypes.GenderRuleRefused, answer.ErrorType);
        Assert.Equal(0, h.Guard.Calls);
    }

    [IntegrationFact]
    public async Task Durable_create_cap_counts_deleted_rows_too()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        for (var i = 0; i < OutingLimits.CreatesPerDay; i++) // batch-loop: test seed
            ctx.Trips.Add(TripBuilder.Plan(owner, DateTime.UtcNow).Visible(OutingVisibilities.InviteOnly).Tombstone(DateTime.UtcNow)
                .With(t => t.OwnerUserId = owner).Build());
        await ctx.SaveChangesAsync();
        var h = Build(ctx);
        var answer = await h.Service.CreateAsync(owner, (await h.Service.HeadAsync(owner))!, PlanBody(OutingVisibilities.WirePrivate));
        Assert.Equal(SocialErrorTypes.CreateLimit, answer.ErrorType);
    }

    [IntegrationFact]
    public async Task Event_takes_a_city_of_the_device_district_and_never_stores_the_point()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        await EnsureDistrictAsync(ctx);
        var h = Build(ctx);
        var head = (await h.Service.HeadAsync(owner))!;
        var body = new CreateTripRequest
        {
            ClientTripId = Guid.NewGuid(), Kind = OutingKinds.WireEvent, Title = "Sunset at the boat club", Seats = 4,
            JoinGender = JoinGenders.Anyone, Visibility = OutingVisibilities.WirePublic, EventAt = DateTimeOffset.UtcNow.AddDays(2),
            CityKey = FakeCityCatalog.Almora, DevicePoint = new DevicePointRequest { Latitude = 29.3919, Longitude = 79.4542 },
            About = "Evening by the lake.",
            Meet = new MeetPointRequest { Name = "Boat Club gate", Landmark = "Near the temple", Latitude = 29.3919, Longitude = 79.4542 },
        };
        Assert.Equal(SocialErrorTypes.PlaceOutsideCity, (await h.Service.CreateAsync(owner, head, body)).ErrorType);

        body.CityKey = EventDistrictFakes.Haldwani;
        var ok = await h.Service.CreateAsync(owner, head, body);
        Assert.True(ok.Ok, ok.ErrorType);
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == ok.Value!.TripId);
        Assert.Equal(EventDistrictFakes.Haldwani, row.CityKey);
        Assert.Equal("Haldwani", row.CityName);
        Assert.Equal("Haldwani", row.PlaceName);
        Assert.Null(row.PlaceDetail);
        Assert.Equal(29.22, row.PlaceLatitude);
        Assert.Equal(79.51, row.PlaceLongitude);
        Assert.Equal(EventDistrictFakes.NainitalDistrict, row.DistrictId);
        Assert.Equal(row.StartDate, row.EndDate);
        Assert.Null(row.DateMode);

        var at = DateTimeOffset.UtcNow.AddDays(3);
        var moved = await h.Service.UpdateAsync(owner, row.Id, new UpdateTripRequest { Version = 1, EventAt = at });
        Assert.True(moved.Ok, moved.ErrorType);
        var after = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == row.Id);
        Assert.Equal(at.UtcDateTime, after.EventAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(row.CityKey, after.CityKey);
        Assert.Equal(row.PlaceName, after.PlaceName);
        Assert.Equal(row.DistrictId, after.DistrictId);
    }

    // Trips.DistrictId may point at a district row: the fake district gets one.
    private static async Task EnsureDistrictAsync(ApplicationDbContext ctx)
    {
        if (await ctx.Districts.AnyAsync(d => d.Id == EventDistrictFakes.NainitalDistrict)) return;
        ctx.Districts.Add(new District
        {
            Id = EventDistrictFakes.NainitalDistrict, Name = "Nainital fake", StateName = "Test", IsActive = false,
            CreatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    [IntegrationFact]
    public async Task Update_checks_version_and_seats_below_joined()
    {
        await using var ctx = CreateContext();
        var (owner, others) = await PeopleAsync(ctx, 3);
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: 6);
        await BuddySeed.MembersAsync(ctx, trip, owner, others);
        await OutingSeed.SyncMemberCountAsync(ctx, trip);
        var h = Build(ctx);

        Assert.Equal(SocialErrorTypes.TripVersionConflict,
            (await h.Service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = 9, Title = "New title here" })).ErrorType);
        Assert.Equal(SocialErrorTypes.SeatsBelowJoined,
            (await h.Service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = 1, Seats = 2 })).ErrorType);
        var ok = await h.Service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = 1, Title = "New title here", Seats = 3 });
        Assert.True(ok.Ok, ok.ErrorType);
        Assert.Equal(2, ok.Value!.Version);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await h.Service.UpdateAsync(others[0], trip, new UpdateTripRequest { Version = 2 })).ErrorType);
    }

    [IntegrationFact]
    public async Task Delete_needs_the_owner_alone_and_leaves_a_tombstone()
    {
        await using var ctx = CreateContext();
        var (owner, others) = await PeopleAsync(ctx, 2);
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.Public);
        await BuddySeed.MembersAsync(ctx, trip, owner, [others[0]]);
        await OutingSeed.SyncMemberCountAsync(ctx, trip);
        var waiting = await OutingSeed.JoinRequestAsync(ctx, trip, owner, others[1]);
        var h = Build(ctx);

        Assert.Equal(SocialErrorTypes.RemoveMembersFirst, (await h.Service.DeleteAsync(owner, trip)).ErrorType);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "TripMembers" SET "Status" = 'Left' WHERE "TripId" = {trip}""");
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "MemberCount" = 0 WHERE "Id" = {trip}""");

        var done = await h.Service.DeleteAsync(owner, trip);
        Assert.True(done.Ok, done.ErrorType);
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        Assert.Equal(OutingStates.Deleted, row.State);
        Assert.NotNull(row.DeletedAt);
        Assert.Equal(JoinRequestStatuses.Closed, await ctx.Set<TripJoinRequest>().Where(r => r.Id == waiting).Select(r => r.Status).SingleAsync());
        Assert.Equal(1, h.Notices.Calls);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await h.Service.DeleteAsync(owner, trip)).ErrorType);
        Assert.Null(await h.Reader.PageAsync(owner, trip));
    }

    [IntegrationFact]
    public async Task Complete_is_refused_before_the_start_and_for_a_rough_plan()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var future = await OutingSeed.PlanAsync(ctx, owner, startInDays: 3);
        var rough = await OutingSeed.RoughPlanAsync(ctx, owner);
        var running = await OutingSeed.PlanAsync(ctx, owner, startInDays: 0);
        var h = Build(ctx);
        Assert.Equal(SocialErrorTypes.TripNotStarted, (await h.Service.CompleteAsync(owner, future)).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotStarted, (await h.Service.CompleteAsync(owner, rough)).ErrorType);
        var ok = await h.Service.CompleteAsync(owner, running);
        Assert.True(ok.Ok, ok.ErrorType);
        Assert.Equal(OutingWireStatuses.Completed, ok.Value!.Status);
        Assert.True((await h.Service.CompleteAsync(owner, running)).Ok);
    }

    [IntegrationFact]
    public async Task Locked_outing_refuses_the_owner_edit_with_ItemLockedByPlan()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var trip = await OutingSeed.PlanAsync(ctx, owner);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "LockedAt" = now() WHERE "Id" = {trip}""");
        var h = Build(ctx);
        Assert.Equal(SocialErrorTypes.ItemLockedByPlan,
            (await h.Service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = 1, Title = "Changed title" })).ErrorType);
        Assert.True((await h.Service.DeleteAsync(owner, trip)).Ok);
    }

    [IntegrationFact]
    public async Task Edit_of_an_ended_not_yet_swept_outing_is_refused_with_TripCompleted()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var plan = await OutingSeed.PlanAsync(ctx, owner);
        var ev = await OutingSeed.EventAsync(ctx, owner);
        await ctx.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "Trips" SET "EndsAt" = now() - interval '2 minutes' WHERE "Id" IN ({plan}, {ev})""");
        var before = await ctx.Trips.AsNoTracking().Where(t => t.Id == ev).Select(t => new { t.EndsAt, t.EventAt, t.EditVersion }).SingleAsync();
        var h = Build(ctx);

        Assert.Equal(SocialErrorTypes.TripCompleted,
            (await h.Service.UpdateAsync(owner, plan, new UpdateTripRequest { Version = 1, Title = "Changed title" })).ErrorType);
        Assert.Equal(SocialErrorTypes.TripCompleted,
            (await h.Service.UpdateAsync(owner, ev, new UpdateTripRequest { Version = 1, EventAt = DateTimeOffset.UtcNow.AddDays(2) })).ErrorType);

        var after = await ctx.Trips.AsNoTracking().Where(t => t.Id == ev).Select(t => new { t.EndsAt, t.EventAt, t.EditVersion }).SingleAsync();
        Assert.Equal(before, after);
        Assert.Equal(OutingStates.Active, await ctx.Trips.Where(t => t.Id == plan).Select(t => t.State).SingleAsync());
        Assert.Equal(1, await ctx.Trips.Where(t => t.Id == plan).Select(t => t.EditVersion).SingleAsync());
    }

    [IntegrationFact]
    public async Task Access_rows_for_a_friends_outing()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 4);
        var (friend, stranger, blockedFriend, member) = (p[0], p[1], p[2], p[3]);
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.Friends);
        await FriendSeed.FriendsAsync(ctx, owner, [friend, blockedFriend, member]);
        ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blockedFriend, BlockedId = owner, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        var access = new OutingAccessGate(ctx);

        Assert.Equal(OutingRole.Owner, await access.RoleAsync(owner, trip));
        var f = await access.ReadAsync(friend, trip);
        Assert.Equal(OutingRole.Visitor, f.Role);
        Assert.True(f.FriendOfOwner);
        Assert.Equal(OutingRole.None, await access.RoleAsync(stranger, trip));
        Assert.Equal(OutingRole.None, await access.RoleAsync(blockedFriend, trip));

        // An unfriend: the member stays a member, a non-member loses the friend access.
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "Friendships" WHERE "UserId" IN ({owner}, {member}, {friend}) AND "FriendUserId" IN ({owner}, {member}, {friend})""");
        Assert.Equal(OutingRole.Joined, await access.RoleAsync(member, trip));
        Assert.Equal(OutingRole.None, await access.RoleAsync(friend, trip));

        var page = await Build(ctx).Reader.PageAsync(member, trip);
        Assert.NotNull(page!.Member);
    }

    // UIB3-04: the page read carries the expense count of TripExpenseState (0 when the trip has no row) in the member block only.
    [IntegrationFact]
    public async Task Page_member_block_carries_the_expense_count_in_the_same_read()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 2);
        var (member, visitor) = (p[0], p[1]);
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.Public);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        await OutingSeed.SyncMemberCountAsync(ctx, trip);
        var reader = Build(ctx).Reader;

        Assert.Equal(0, (await reader.PageAsync(member, trip))!.Member!.ExpenseCount);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "TripExpenseState" ("TripId", "ExpenseCount") VALUES ({trip}, 3)""");
        Assert.Equal(3, (await reader.PageAsync(owner, trip))!.Member!.ExpenseCount);
        Assert.Equal(3, (await reader.PageAsync(member, trip))!.Member!.ExpenseCount);
        Assert.Null((await reader.PageAsync(visitor, trip))!.Member);
    }

    [IntegrationFact]
    public async Task Private_outing_is_404_for_a_stranger_and_a_friend()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 2);
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.InviteOnly);
        await FriendSeed.FriendsAsync(ctx, owner, [p[0]]);
        var reader = Build(ctx).Reader;
        Assert.Null(await reader.PageAsync(p[0], trip));
        Assert.Null(await reader.PageAsync(p[1], trip));
        Assert.NotNull(await reader.PageAsync(owner, trip));
    }

    [IntegrationFact]
    public async Task Seat_race_200_parallel_takes_on_5_seats_end_at_5()
    {
        Guid trip;
        await using (var ctx = CreateContext())
        {
            var (owner, _) = await PeopleAsync(ctx, 0);
            trip = await OutingSeed.PlanAsync(ctx, owner, seats: 5);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(async _ =>
        {
            await using var c = CreateContext();
            await using var tx = await c.Database.BeginTransactionAsync();
            var taken = await new OutingSeats(c).TakeAsync(trip);
            await tx.CommitAsync();
            return taken;
        }));
        Assert.Equal(5, results.Count(r => r is not null));
        await using var check = CreateContext();
        Assert.Equal(5, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            check.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "MemberCount" = "Seats" + 1 WHERE "Id" = {trip}"""));
        Assert.Contains("ck_trips_members", (ex.InnerException as PostgresException ?? ex as PostgresException)?.ConstraintName ?? ex.Message);
    }

    [IntegrationFact]
    public async Task Seats_need_the_callers_transaction()
    {
        await using var ctx = CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OutingSeats(ctx).TakeAsync(Guid.NewGuid()));
    }

    [IntegrationFact]
    public async Task Places_are_read_in_order_and_hasDays_follows_the_rows()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var trip = await OutingSeed.PlanAsync(ctx, owner);
        await OutingSeed.PlacesAsync(ctx, trip, 3);
        var places = await new OutingPlacesReader(ctx).ReadAsync(trip);
        var stored = await ctx.TripPlaces.Where(p => p.TripId == trip).OrderBy(p => p.Position).Select(p => p.SpotId).ToListAsync();
        Assert.Equal(stored, places.All.Select(p => p.SpotId).ToList());
        Assert.Equal(OutingPlaces.Empty, await new OutingPlacesReader(ctx).ReadAsync(Guid.NewGuid()));
    }

    [IntegrationFact]
    public async Task Mine_tabs_are_separate_keyset_lists()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 1);
        for (var i = 0; i < 3; i++) await OutingSeed.PlanAsync(ctx, owner); // batch-loop: test seed
        var other = await OutingSeed.PlanAsync(ctx, p[0]);
        await BuddySeed.MembersAsync(ctx, other, p[0], [owner]);
        var reader = Build(ctx).Reader;

        var first = (await reader.MineAsync(owner, OutingMineTabs.Mine, null, null, 2))!;
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        var second = (await reader.MineAsync(owner, OutingMineTabs.Mine, null, first.NextCursor, 2))!;
        Assert.Single(second.Items);
        Assert.Null(second.NextCursor);
        Assert.Empty(first.Items.Select(i => i.TripId).Intersect(second.Items.Select(i => i.TripId)));
        Assert.All(first.Items, c => Assert.Equal(OutingMyStates.Owner, c.MyState));

        var joined = (await reader.MineAsync(owner, OutingMineTabs.Joined, null, null, 20))!;
        Assert.Equal(other, Assert.Single(joined.Items).TripId);
        Assert.Equal(OutingMyStates.Member, joined.Items[0].MyState);
        Assert.Null(joined.Items[0].Locked);
        Assert.Null(await reader.MineAsync(owner, OutingMineTabs.Mine, null, "forged-cursor", 2));
    }

    [IntegrationFact]
    public async Task Completion_sweep_completes_ended_rows_and_closes_their_requests()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 1);
        var ended = await OutingSeed.PlanAsync(ctx, owner);
        var live = await OutingSeed.PlanAsync(ctx, owner);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "EndsAt" = now() - interval '1 minute' WHERE "Id" = {ended}""");
        var request = await OutingSeed.JoinRequestAsync(ctx, ended, owner, p[0]);

        var done = await OutingCompletionSweep.RunBatchAsync(ctx, CancellationToken.None);
        Assert.Contains(ended, done);
        Assert.DoesNotContain(live, done);
        Assert.Equal(OutingStates.Completed, await ctx.Trips.Where(t => t.Id == ended).Select(t => t.State).SingleAsync());
        Assert.Equal(JoinRequestStatuses.Closed, await ctx.Set<TripJoinRequest>().Where(r => r.Id == request).Select(r => r.Status).SingleAsync());
        var again = await OutingCompletionSweep.RunBatchAsync(ctx, CancellationToken.None);
        Assert.DoesNotContain(ended, again);
    }

    private sealed class FakeSpots : ITripSpotCache
    {
        public Task<CachedCitySpots?> GetAsync(long cityKey, CancellationToken ct = default) => Task.FromResult<CachedCitySpots?>(new CachedCitySpots
        {
            CityKey = cityKey, CityName = "Nainital", Status = TripSpotStatuses.Ready,
            Spots = Enumerable.Range(1, 70).Select(i => new RentNearBy.Core.DTOs.Responses.TripSpotDto
            {
                Id = $"spot-{i}", Name = $"Place {i}", Category = "attraction", Latitude = 29.38, Longitude = 79.45,
            }).ToList(),
        });

        public Task InvalidateAsync(long cityKey) => Task.CompletedTask;
    }

    private static OutingPlacesService Places(ApplicationDbContext ctx, RecordingLiveHints hints)
        => new(ctx, new OutingAccessGate(ctx), new OutingPlacesReader(ctx), new FakeSpots(), SocialTestSeams.Limits(10, plus: true),
            hints, TimeProvider.System, NullLogger<OutingPlacesService>.Instance);

    private static PutPlacesRequest PutBody(int version, params (string SpotId, int? Day)[] places) => new()
    {
        Version = version, Places = places.Select(p => new PlaceRefItemRequest { SpotId = p.SpotId, Day = p.Day }).ToList(),
    };

    [IntegrationFact]
    public async Task Places_put_snapshots_from_the_cache_with_version_and_day_range()
    {
        await using var ctx = CreateContext();
        var (owner, p) = await PeopleAsync(ctx, 1);
        var trip = await OutingSeed.PlanAsync(ctx, owner, nights: 2);
        await BuddySeed.MembersAsync(ctx, trip, owner, [p[0]]);
        var hints = new RecordingLiveHints();
        var service = Places(ctx, hints);

        var saved = await service.PutAsync(owner, trip, PutBody(0, ("spot-2", 1), ("spot-1", 3)));
        Assert.True(saved.Ok, saved.ErrorType);
        Assert.Equal(1, saved.Value!.Version);
        Assert.Equal(["spot-2", "spot-1"], saved.Value.Items.Select(i => i.SpotId).ToList());
        Assert.Equal("Place 2", saved.Value.Items[0].Name);
        Assert.Contains(hints.PlanWatchers, x => x.TripId == trip && x.Scope == OutingLive.Places);

        Assert.Equal(SocialErrorTypes.TripVersionConflict, (await service.PutAsync(owner, trip, PutBody(0, ("spot-3", null)))).ErrorType);
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await service.PutAsync(owner, trip, PutBody(1, ("spot-3", 4)))).ErrorType);
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await service.PutAsync(owner, trip, PutBody(1, ("nope", null)))).ErrorType);
        Assert.Equal(SocialErrorTypes.InvalidPlan,
            (await service.PutAsync(owner, trip, PutBody(1, Enumerable.Range(1, OutingLimits.MaxPlaces + 1).Select(i => ($"spot-{i}", (int?)null)).ToArray()))).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await service.PutAsync(p[0], trip, PutBody(1))).ErrorType);

        var read = await service.GetAsync(p[0], trip);
        Assert.True(read.Ok);
        Assert.Equal(2, read.Value!.Items.Count);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await service.GetAsync(Guid.NewGuid(), trip)).ErrorType);
    }

    [IntegrationFact]
    public async Task Event_has_no_places()
    {
        await using var ctx = CreateContext();
        var (owner, _) = await PeopleAsync(ctx, 0);
        var trip = await OutingSeed.EventAsync(ctx, owner);
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await Places(ctx, new RecordingLiveHints()).PutAsync(owner, trip, PutBody(0, ("spot-1", null)))).ErrorType);
    }
}
