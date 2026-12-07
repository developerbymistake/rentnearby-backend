using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Rides.BEA;

// Lane BE-A against a real PostgreSQL + PostGIS (RENTNEARBY_TEST_DB); skipped without it. Needs the fresh InitialCreate with the
// Meet* columns and the ride checks (not generated in this workflow).
public class RideCreateIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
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

    // The real limit guard over the real counts, with fixed Free (1 ride) or Plus (6 rides) numbers.
    private static OutingService Build(ApplicationDbContext ctx, bool plus = false)
    {
        ISeekerLimits seeker = SocialTestSeams.Limits(10, plus);
        var reader = new OutingReader(ctx, seeker, new ConfigurationBuilder().Build(), TimeProvider.System);
        var ac = SocialTestSeams.AfterCommit(ctx);
        return new OutingService(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), EventDistrictFakes.Rule(),
            new OutingLimitGuard(ctx, seeker), SocialTestSeams.GroupChat(ctx, ac), new NoNotices(), new NoticeWriter(ctx), new NoClosure(),
            new SavedJourneyRepository(ctx), new RecordingLiveHints(), reader, seeker, TimeProvider.System, NullLogger<OutingService>.Instance, null!);
    }

    private static async Task<Guid> OwnerAsync(ApplicationDbContext ctx)
    {
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Male);
        return id;
    }

    private static CreateTripRequest Body(string visibility = OutingVisibilities.WirePrivate) => new()
    {
        ClientTripId = Guid.NewGuid(), Kind = OutingKinds.WireRide, Title = "Sunday lake ride", About = "Easy pace.", Seats = 11,
        JoinGender = JoinGenders.Anyone, Visibility = visibility, CityKey = FakeCityCatalog.Nainital,
        EventAt = DateTimeOffset.UtcNow.AddDays(5),
        Meet = new MeetPointRequest
        {
            Name = "Kathgodam Station", Detail = "Nainital district", Landmark = "Gate 2, near the tea stall", Latitude = 10.5, Longitude = 77.5,
        },
    };

    [IntegrationFact]
    public async Task Create_ride_stores_one_row_with_the_meeting_point_and_one_date()
    {
        await using var ctx = CreateContext();
        var owner = await OwnerAsync(ctx);
        var service = Build(ctx);
        var head = (await service.HeadAsync(owner))!;

        var created = await service.CreateAsync(owner, head, Body());
        Assert.True(created.Ok, created.ErrorType);
        Assert.True(created.Created);
        Assert.Equal(OutingKinds.WireRide, created.Value!.Kind);
        Assert.Equal("Kathgodam Station", created.Value.Meet!.Name);
        Assert.False(created.Value.Member!.Arrange!.CanRequestTaxi);

        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == created.Value.TripId);
        Assert.Equal(OutingKinds.Ride, row.Kind);
        Assert.Null(row.DateMode);
        Assert.Equal(row.StartDate, row.EndDate);
        Assert.Equal(OutingClock.EventDate(row.EventAt!.Value), row.StartDate);
        Assert.Equal(OutingClock.EndsAtEvent(row.EventAt.Value), row.EndsAt);
        Assert.Equal(("Kathgodam Station", "Nainital district", "Gate 2, near the tea stall"), (row.MeetName, row.MeetDetail, row.MeetLandmark));
        Assert.Equal((10.5, 77.5), (row.MeetLatitude!.Value, row.MeetLongitude!.Value));
        Assert.Equal(FakeCityCatalog.Nainital, row.CityKey);
        Assert.Null(row.PlaceName);
        // The meeting point is in no seeded active district: null, never the destination's district.
        Assert.Null(row.DistrictId);
        Assert.Equal(1, await ctx.Set<ChatRoom>().CountAsync(r => r.TripId == row.Id && r.Kind == ChatKinds.Trip));
    }

    [IntegrationFact]
    public async Task Free_creates_one_open_ride_then_RideLimitReached_while_plans_stay_free()
    {
        await using var ctx = CreateContext();
        var owner = await OwnerAsync(ctx);
        var service = Build(ctx);
        var head = (await service.HeadAsync(owner))!;

        Assert.True((await service.CreateAsync(owner, head, Body())).Ok);
        var second = await service.CreateAsync(owner, head, Body());
        Assert.Equal(SocialErrorTypes.RideLimitReached, second.ErrorType);
        var data = Assert.IsType<LimitData>(second.ErrorData);
        Assert.Equal((OutingKinds.WireRide, 1, 1), (data.Kind, data.Limit, data.Used));
        var counts = await OutingLimitFacts.ReadCountsAsync(ctx, owner);
        Assert.Equal((1, 0, 0), (counts.OpenRides, counts.OpenPlans, counts.OpenEvents));
    }

    [IntegrationFact]
    public async Task Plus_creates_up_to_six_rides()
    {
        await using var ctx = CreateContext();
        var owner = await OwnerAsync(ctx);
        var service = Build(ctx, plus: true);
        var head = (await service.HeadAsync(owner))!;
        for (var i = 0; i < 6; i++) Assert.True((await service.CreateAsync(owner, head, Body())).Ok); // batch-loop: test seed
        // The limit guard runs before the daily create cap (6 per kind), so the 7th is the ride limit.
        Assert.Equal(SocialErrorTypes.RideLimitReached, (await service.CreateAsync(owner, head, Body())).ErrorType);
    }

    [IntegrationFact]
    public async Task A_new_account_creates_one_public_ride_in_its_first_day()
    {
        await using var ctx = CreateContext();
        var owner = await OwnerAsync(ctx);
        var service = Build(ctx, plus: true);
        Assert.True((await service.CreateAsync(owner, (await service.HeadAsync(owner))!, Body(OutingVisibilities.WirePublic))).Ok);
        var head = (await service.HeadAsync(owner))!;
        Assert.Equal(1, head.PublicRides);
        Assert.Equal(SocialErrorTypes.SocialOnHold, (await service.CreateAsync(owner, head, Body(OutingVisibilities.WirePublic))).ErrorType);
    }

    [IntegrationFact]
    public async Task A_ride_body_without_meet_or_with_a_device_point_is_refused_before_any_row()
    {
        await using var ctx = CreateContext();
        var owner = await OwnerAsync(ctx);
        var service = Build(ctx);
        var head = (await service.HeadAsync(owner))!;
        var noMeet = Body();
        noMeet.Meet = null;
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await service.CreateAsync(owner, head, noMeet)).ErrorType);
        var device = Body();
        device.DevicePoint = new DevicePointRequest { Latitude = 29.38, Longitude = 79.45 };
        Assert.Equal(SocialErrorTypes.InvalidPlan, (await service.CreateAsync(owner, head, device)).ErrorType);
        Assert.Equal(0, await ctx.Trips.CountAsync(t => t.OwnerUserId == owner));
    }
}
