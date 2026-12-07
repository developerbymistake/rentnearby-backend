using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Rides.Fix;

// Fixer lane against a real PostgreSQL + PostGIS (RENTNEARBY_TEST_DB); skipped without it. Needs the fresh InitialCreate with the
// Meet* columns and the ride checks. A ride's start time edit that moves its IST day closes the open stay asks of the old night
// (same rule as the plan date edit); a booked stay refuses the edit under the trip row lock.
public class RideDayMoveIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class NoNotices : IOutingNotices
    {
        public Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default) => Task.CompletedTask;
        public Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static (OutingService Service, RecordingTripNotifier Notifier) Build(ApplicationDbContext ctx)
    {
        ISeekerLimits seeker = SocialTestSeams.Limits(10, plus: true);
        var reader = new OutingReader(ctx, seeker, new ConfigurationBuilder().Build(), TimeProvider.System);
        var ac = SocialTestSeams.AfterCommit(ctx);
        var notifier = new RecordingTripNotifier();
        var closure = new TripEnquiryClosure(ctx, new UnitOfWork(ctx), new RecordingTripChatService(), notifier, NullLogger<TripEnquiryClosure>.Instance);
        var service = new OutingService(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), EventDistrictFakes.Rule(),
            new OutingLimitGuard(ctx, seeker), SocialTestSeams.GroupChat(ctx, ac), new NoNotices(), new NoticeWriter(ctx), closure,
            new SavedJourneyRepository(ctx), new RecordingLiveHints(), reader, seeker, TimeProvider.System, NullLogger<OutingService>.Instance, null!);
        return (service, notifier);
    }

    // 12:00 IST, `days` days from today (IST): far from midnight, so a one-hour move keeps the day.
    private static DateTimeOffset NoonIst(int days)
        => new(IstTime.TodayIst(DateTime.UtcNow).AddDays(days).ToDateTime(new TimeOnly(6, 30)), TimeSpan.Zero);

    private static CreateTripRequest Body(DateTimeOffset at) => new()
    {
        ClientTripId = Guid.NewGuid(), Kind = OutingKinds.WireRide, Title = "Sunday lake ride", About = "Easy pace.", Seats = 11,
        JoinGender = JoinGenders.Anyone, Visibility = OutingVisibilities.WirePrivate, CityKey = FakeCityCatalog.Nainital, EventAt = at,
        Meet = new MeetPointRequest { Name = "Kathgodam Station", Detail = "Nainital district", Landmark = "Gate 2", Latitude = 10.5, Longitude = 77.5 },
    };

    private async Task<(Guid Owner, Guid Host, Guid Trip, DateOnly Day)> RideAsync(ApplicationDbContext ctx, OutingService service)
    {
        var users = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, users[0], SocialGenders.Male);
        var created = await service.CreateAsync(users[0], (await service.HeadAsync(users[0]))!, Body(NoonIst(5)));
        Assert.True(created.Ok, created.ErrorType);
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == created.Value!.TripId);
        return (users[0], users[1], row.Id, row.StartDate!.Value);
    }

    private static async Task<Guid> StayAskAsync(ApplicationDbContext ctx, Guid trip, Guid traveller, Guid host, DateOnly checkIn, string status)
    {
        var id = Guid.NewGuid();
        ctx.TripEnquiries.Add(new TripEnquiry
        {
            Id = id, TripId = trip, TravellerUserId = traveller, OwnerUserId = host, Kind = TripEnquiryKinds.Stay, ListingId = Guid.NewGuid(),
            ListingName = "Lake View Stay", Status = status, Day = 1, StepKey = TripStayDates.StepKey,
            CheckIn = checkIn, CheckOut = checkIn.AddDays(OutingLimits.RideStayNights), ExpiresAt = DateTime.UtcNow.AddDays(1),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        return id;
    }

    private static async Task<int> VersionAsync(ApplicationDbContext ctx, Guid trip)
        => await ctx.Trips.AsNoTracking().Where(t => t.Id == trip).Select(t => t.EditVersion).SingleAsync();

    [IntegrationFact]
    public async Task Moving_the_ride_to_another_day_closes_the_open_stay_ask_of_the_old_night_and_tells_the_host()
    {
        await using var ctx = CreateContext();
        var (service, notifier) = Build(ctx);
        var (owner, host, trip, day) = await RideAsync(ctx, service);
        var ask = await StayAskAsync(ctx, trip, owner, host, day, TripEnquiryStatuses.Asked);

        var moved = await service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = await VersionAsync(ctx, trip), EventAt = NoonIst(7) });
        Assert.True(moved.Ok, moved.ErrorType);

        var row = await ctx.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == ask);
        Assert.Equal((TripEnquiryStatuses.Closed, TripCloseReasons.TripDatesChanged), (row.Status, row.FailReason));
        Assert.Equal(day.AddDays(2), (await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip)).StartDate);
        Assert.Contains($"datesmoved:{ask}", notifier.Keys);
        Assert.Contains(notifier.Events, n => n.Title.EndsWith("Enquiry closed", StringComparison.Ordinal));
    }

    [IntegrationFact]
    public async Task A_time_edit_on_the_same_day_keeps_the_stay_ask_open()
    {
        await using var ctx = CreateContext();
        var (service, notifier) = Build(ctx);
        var (owner, host, trip, day) = await RideAsync(ctx, service);
        var ask = await StayAskAsync(ctx, trip, owner, host, day, TripEnquiryStatuses.Asked);

        var moved = await service.UpdateAsync(owner, trip,
            new UpdateTripRequest { Version = await VersionAsync(ctx, trip), EventAt = NoonIst(5).AddHours(1) });
        Assert.True(moved.Ok, moved.ErrorType);
        Assert.Equal(TripEnquiryStatuses.Asked, (await ctx.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == ask)).Status);
        Assert.Empty(notifier.Keys);
    }

    [IntegrationFact]
    public async Task A_booked_stay_refuses_the_day_move_and_nothing_changes()
    {
        await using var ctx = CreateContext();
        var (service, _) = Build(ctx);
        var (owner, host, trip, day) = await RideAsync(ctx, service);
        var booked = await StayAskAsync(ctx, trip, owner, host, day, TripEnquiryStatuses.ConfirmedByBoth);
        var version = await VersionAsync(ctx, trip);

        var moved = await service.UpdateAsync(owner, trip, new UpdateTripRequest { Version = version, EventAt = NoonIst(7) });
        Assert.Equal(TaxiRequestErrorTypes.PlanLocked, moved.ErrorType);
        Assert.Equal(version, await VersionAsync(ctx, trip));
        Assert.Equal(TripEnquiryStatuses.ConfirmedByBoth, (await ctx.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == booked)).Status);
    }
}
