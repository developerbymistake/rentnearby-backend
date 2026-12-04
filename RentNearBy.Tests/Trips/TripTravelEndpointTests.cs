using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities.TaxiRequests;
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
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Trips;

// PUT /trips/{id}/travel end to end on PostgreSQL: owner only (404 for anyone else), version, write gate, taxi lock, bounds,
// the dates written, members told once. Needs RENTNEARBY_TEST_DB; skipped without it.
public class TripTravelEndpointTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static ClaimsPrincipal Principal(Guid userId)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));

    private static int StatusOf(IResult r) => ((IStatusCodeHttpResult)r).StatusCode ?? 200;

    private static string? TypeOf(IResult r) => (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;

    private static async Task<IResult> PutAsync(ApplicationDbContext ctx, Guid tripId, Guid caller, TravelRequest body)
    {
        var limits = SocialTestSeams.Limits(4);
        var groupChat = SocialTestSeams.GroupChat(ctx, SocialTestSeams.AfterCommit(ctx));
        var reader = new OutingReader(ctx, limits, new ConfigurationBuilder().Build(), TimeProvider.System);
        return await TripTravelHandlers.Put(tripId, body, new TravelRequestValidator(), Principal(caller), ctx, new InMemoryRateLimitService(),
            new DefaultHttpContext(), limits, new NoticeWriter(ctx), groupChat, new RecordingLiveHints(), reader, new NoChat(), new NoNotifier(),
            new UnitOfWork(ctx), NullLoggerFactory.Instance, default);
    }

    private static TravelRequest Exact(DateOnly start, DateOnly end, int version, int adults = 2, int children = 1) => new()
    {
        When = new WhenRequest { Mode = "exact", StartDate = start, EndDate = end }, Adults = adults, Children = children, Version = version,
    };

    private static DateOnly Today => IstTime.TodayIst(DateTime.UtcNow);

    [IntegrationFact]
    public async Task Owner_moves_a_rough_plan_to_exact_dates()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await OutingSeed.RoughPlanAsync(ctx, owner);

        var result = await PutAsync(ctx, trip, owner, Exact(Today.AddDays(5), Today.AddDays(7), 1));

        Assert.Equal(200, StatusOf(result));
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        Assert.Equal((OutingDateModes.Exact, (DateOnly?)Today.AddDays(5), (DateOnly?)Today.AddDays(7)), (row.DateMode, row.StartDate, row.EndDate));
        Assert.Equal(((short?)2, (short?)1), (row.Adults, row.Children));
        Assert.Null(row.WindowMonths);
        Assert.Equal(OutingClock.EndsAtExact(Today.AddDays(7)), DateTime.SpecifyKind(row.EndsAt, DateTimeKind.Utc));
        Assert.Equal(2, row.EditVersion);
    }

    [IntegrationFact]
    public async Task A_stranger_gets_not_found_and_an_old_version_a_conflict()
    {
        await using var ctx = CreateContext();
        var p = await BuddySeed.UsersAsync(ctx, 2);
        var trip = await OutingSeed.PlanAsync(ctx, p[0]);

        Assert.Equal(404, StatusOf(await PutAsync(ctx, trip, p[1], Exact(Today.AddDays(5), Today.AddDays(6), 1))));
        var stale = await PutAsync(ctx, trip, p[0], Exact(Today.AddDays(5), Today.AddDays(6), 7));
        Assert.Equal((409, SocialErrorTypes.TripVersionConflict), (StatusOf(stale), TypeOf(stale)));
    }

    [IntegrationFact]
    public async Task Bounds_answer_their_types()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await OutingSeed.PlanAsync(ctx, owner);

        Assert.Equal(SocialErrorTypes.TripTooLong, TypeOf(await PutAsync(ctx, trip, owner, Exact(Today.AddDays(1), Today.AddDays(7), 1))));
        Assert.Equal(SocialErrorTypes.TripDatesInvalid, TypeOf(await PutAsync(ctx, trip, owner, Exact(Today.AddDays(-1), Today.AddDays(1), 1))));
        Assert.Equal(SocialErrorTypes.PeopleInvalid, TypeOf(await PutAsync(ctx, trip, owner, Exact(Today.AddDays(1), Today.AddDays(2), 1, 10, 5))));
    }

    [IntegrationFact]
    public async Task An_active_taxi_request_locks_dates_and_people()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await OutingSeed.PlanAsync(ctx, owner);
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        ctx.Set<TaxiRequest>().Add(new TaxiRequest
        {
            Id = Guid.NewGuid(), TripId = trip, TravellerUserId = owner, Status = RequestStates.Open, WantPickup = true,
            DispatchCityKey = row.CityKey, MatchToCityKey = row.CityKey, Seats = 4, Travellers = 1,
            DateFrom = row.StartDate!.Value, DateTo = row.StartDate.Value, SightseeingDatesJson = "[]", TripSnapshotJson = "{}",
        });
        await ctx.SaveChangesAsync();

        var moved = await PutAsync(ctx, trip, owner, Exact(row.StartDate.Value.AddDays(1), row.EndDate!.Value, 1));
        Assert.Equal((409, TaxiRequestErrorTypes.PlanLocked), (StatusOf(moved), TypeOf(moved)));
    }

    [IntegrationFact]
    public async Task A_locked_plan_without_a_stored_party_compares_the_going_default()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await OutingSeed.PlanAsync(ctx, owner);
        await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Adults, (short?)null).SetProperty(t => t.Children, (short?)null).SetProperty(t => t.MemberCount, (short)2));
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        ctx.Set<TaxiRequest>().Add(new TaxiRequest
        {
            Id = Guid.NewGuid(), TripId = trip, TravellerUserId = owner, Status = RequestStates.Open, WantPickup = true,
            DispatchCityKey = row.CityKey, MatchToCityKey = row.CityKey, Seats = 4, Travellers = 3,
            DateFrom = row.StartDate!.Value, DateTo = row.StartDate.Value, SightseeingDatesJson = "[]", TripSnapshotJson = "{}",
        });
        await ctx.SaveChangesAsync();
        var (adults, children) = OutingFields.DefaultParty(row.MemberCount);
        Assert.Equal((3, 0), (adults, children));

        var unchanged = await PutAsync(ctx, trip, owner, Exact(row.StartDate.Value, row.EndDate!.Value, row.EditVersion, adults, children));
        Assert.Equal(200, StatusOf(unchanged));
        var saved = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        Assert.Equal(((short?)3, (short?)0), (saved.Adults, saved.Children));

        var changed = await PutAsync(ctx, trip, owner, Exact(row.StartDate.Value, row.EndDate.Value, saved.EditVersion, 4, 0));
        Assert.Equal((409, TaxiRequestErrorTypes.PlanLocked), (StatusOf(changed), TypeOf(changed)));
    }

    [IntegrationFact]
    public async Task Hidden_and_completed_outings_refuse_the_write()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var hidden = await OutingSeed.PlanAsync(ctx, owner);
        var done = await OutingSeed.PlanAsync(ctx, owner);
        await ctx.Trips.Where(t => t.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
        await ctx.Trips.Where(t => t.Id == done).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.State, OutingStates.Completed).SetProperty(t => t.CompletedAt, DateTime.UtcNow));

        Assert.Equal(SocialErrorTypes.OutingHidden, TypeOf(await PutAsync(ctx, hidden, owner, Exact(Today.AddDays(5), Today.AddDays(6), 1))));
        Assert.Equal(SocialErrorTypes.TripCompleted, TypeOf(await PutAsync(ctx, done, owner, Exact(Today.AddDays(5), Today.AddDays(6), 1))));
    }

    [IntegrationFact]
    public async Task An_event_takes_people_only()
    {
        await using var ctx = CreateContext();
        var owner = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var trip = await OutingSeed.EventAsync(ctx, owner);

        Assert.Equal(SocialErrorTypes.InvalidPlan, TypeOf(await PutAsync(ctx, trip, owner, Exact(Today.AddDays(3), Today.AddDays(3), 1))));
        Assert.Equal(200, StatusOf(await PutAsync(ctx, trip, owner, new TravelRequest { Adults = 4, Children = 0, Version = 1 })));
        var row = await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        Assert.Equal(((short?)4, (short?)0), (row.Adults, row.Children));
    }

    private sealed class NoChat : ITripChatService
    {
        public Task<TripChatPost> PostAsync(Conversation c, Guid senderId, string type, object payload, string preview)
            => Task.FromResult(new TripChatPost(c, new Message { Id = Guid.NewGuid(), ConversationId = c.Id, SenderId = senderId, Type = type }, 0, true));

        public Task<TripChatPost> PostSystemAsync(Conversation c, Guid actorUserId, string kind, string text)
            => Task.FromResult(new TripChatPost(c, new Message { Id = Guid.NewGuid(), ConversationId = c.Id, SenderId = actorUserId, Type = "system" }, 0, true));

        public Task<TripChatPost?> RewriteStatusAsync(Guid messageId, string status) => Task.FromResult<TripChatPost?>(null);

        public Task<Guid?> FindCardMessageIdAsync(Guid conversationId, string type, Guid enquiryId) => Task.FromResult<Guid?>(null);

        public Task AfterCommitAsync(IEnumerable<TripChatPost> posts) => Task.CompletedTask;
    }

    private sealed class NoNotifier : ITripNotifier
    {
        public Task SendAsync(NotificationEvent n) => Task.CompletedTask;

        public Task PublishLiveAsync(IEnumerable<NotificationEvent> events) => Task.CompletedTask;

        public Task<bool> SendOnceAsync(NotificationEvent n, string dedupeKey, Guid? tripId, Guid? enquiryId, DateTime? expiresAtUtc = null) => Task.FromResult(true);

        public Task<TripSendOutcome> TrySendOnceAsync(NotificationEvent n, string dedupeKey, Guid? tripId, Guid? enquiryId, DateTime? expiresAtUtc = null)
            => Task.FromResult(TripSendOutcome.Sent);
    }
}
