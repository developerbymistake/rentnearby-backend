using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Integration;

// Written for PostgreSQL (RENTNEARBY_TEST_DB); skipped without it. The 15 and 7 day pass (claims, who gets it, once only) and
// the Home card read.
public class TripRemindersIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly DateOnly Today = IstTime.TodayIst(DateTime.UtcNow);
    private static readonly DateTime Morning = IstTime.AtUtc(Today, 10);

    // A plan that starts in startIn days, made two days ago.
    private static async Task<Guid> PlanAsync(ApplicationDbContext ctx, Guid owner, int startIn)
    {
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax, startInDays: startIn, nights: 2);
        var made = IstTime.IstMidnightUtc(Today).AddDays(-2);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Trips" SET "CreatedAt" = {made} WHERE "Id" = {trip}""");
        return trip;
    }

    private async Task RunAsync()
    {
        await using var ctx = CreateContext();
        await TripHeadsUpRunner.RunAsync(ctx, new UnitOfWork(ctx), new RecordingTripNotifier(), null, Morning, 200,
            NullLogger.Instance, CancellationToken.None);
    }

    private async Task<List<NotificationEvent>> RowsAsync(Guid user)
    {
        await using var ctx = CreateContext();
        return await ctx.NotificationEvents.AsNoTracking().Where(n => n.TargetUserId == user).ToListAsync();
    }

    private static TripEnquiry Enquiry(Guid trip, Guid traveller, Guid owner, string kind, string status) => new()
    {
        Id = Guid.NewGuid(), TripId = trip, TravellerUserId = traveller, OwnerUserId = owner, Kind = kind, ListingId = Guid.NewGuid(),
        ListingName = "Hill View", Status = status, StepKey = "stay:1", ExpiresAt = DateTime.UtcNow.AddDays(1), CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    [IntegrationFact]
    public async Task Fifteen_days_tells_owner_and_members_once_even_on_two_instances()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 3);
            var trip = await PlanAsync(ctx, p[0], 15);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1], p[2]]);
        }

        await Task.WhenAll(RunAsync(), RunAsync());
        await RunAsync();

        var owner = Assert.Single(await RowsAsync(p[0]));
        Assert.Equal("Your trip is in 15 days", owner.Title);
        Assert.Equal("Find your stay and taxi.", owner.Body);
        Assert.Equal(NotificationTypes.TripStartsIn15Days, owner.Type);
        Assert.Equal("Find your stay and taxi.", Assert.Single(await RowsAsync(p[1])).Body);
        Assert.Single(await RowsAsync(p[2]));
        await using var check = CreateContext();
        var key = $"ev:{owner.Id:N}";
        Assert.True(await check.OutboxMessages.AnyAsync(o => o.Key == key));
    }

    // An event asks for a taxi only, on its heads up and on its Home card; the member gets no state of the owner.
    [IntegrationFact]
    public async Task Event_heads_up_and_home_card_are_taxi_only_for_owner_and_member()
    {
        List<Guid> p;
        Guid trip;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 2);
            trip = await OutingSeed.EventAsync(ctx, p[0], OutingVisibilities.InviteOnly);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1]]);
            await MoveEventAsync(ctx, trip, 12);
        }

        await RunAsync();
        await RunAsync();

        foreach (var user in p)
        {
            var row = Assert.Single(await RowsAsync(user));
            Assert.Equal(("Your event is in 12 days", "Find your taxi."), (row.Title, row.Body));
            Assert.Contains(trip.ToString(), row.ActionArgumentsJson);
        }

        await using (var ctx = CreateContext()) await MoveEventAsync(ctx, trip, 0);
        await using var read = CreateContext();
        var owner = Assert.Single((await Reader(read).ReadAsync(p[0])).Items);
        Assert.Equal(("running", "none"), (owner.Phase, owner.Taxi!.State));
        Assert.Null(owner.Stay);
        Assert.NotNull(owner.EventAt);
        var member = Assert.Single((await Reader(read).ReadAsync(p[1])).Items);
        Assert.Equal("running", member.Phase);
        Assert.Null(member.Taxi);
        Assert.Null(member.Stay);
    }

    // The event on the IST day startIn days from now (18:00 IST), made two days ago.
    private static async Task MoveEventAsync(ApplicationDbContext ctx, Guid trip, int startIn)
    {
        var date = Today.AddDays(startIn);
        var at = IstTime.AtUtc(date, 18);
        var ends = IstTime.IstMidnightUtc(date.AddDays(1));
        var made = IstTime.IstMidnightUtc(Today).AddDays(-2);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Trips" SET "EventAt" = {at}, "StartDate" = {date}, "EndDate" = {date}, "EndsAt" = {ends}, "CreatedAt" = {made}
            WHERE "Id" = {trip}
            """);
    }

    [IntegrationFact]
    public async Task HeadsUp_only_joined()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 6);
            var trip = await PlanAsync(ctx, p[0], 12);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1], p[4], p[5]]);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[2]], TripMemberStatuses.Left);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[3]], TripMemberStatuses.Removed);
            ctx.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = p[4], BlockedId = p[0], CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            var paused = p[5];
            await ctx.Users.Where(u => u.Id == paused).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        }

        await RunAsync();

        Assert.Single(await RowsAsync(p[1]));
        foreach (var other in p.Skip(2)) Assert.Empty(await RowsAsync(other));
    }

    [IntegrationFact]
    public async Task HeadsUp_mute()
    {
        List<Guid> p;
        Guid trip;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 2);
            trip = await PlanAsync(ctx, p[0], 10);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1]]);
            await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.MutedAt, DateTime.UtcNow));
        }

        await RunAsync();
        Assert.Empty(await RowsAsync(p[0]));
        Assert.Single(await RowsAsync(p[1]));

        await using (var ctx = CreateContext())
            await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.MutedAt, (DateTime?)null));
        await RunAsync();
        await RunAsync();
        Assert.Single(await RowsAsync(p[0]));
        Assert.Single(await RowsAsync(p[1]));
    }

    [IntegrationFact]
    public async Task Locked_hidden_completed_new_and_arranged_trips_tell_the_owner_nothing()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 6);
            var locked = await PlanAsync(ctx, p[0], 10);
            var hidden = await PlanAsync(ctx, p[1], 10);
            var done = await PlanAsync(ctx, p[2], 10);
            await OutingSeed.PlanAsync(ctx, p[3], startInDays: 10);
            var arranged = await PlanAsync(ctx, p[4], 10);
            await ctx.Trips.Where(t => t.Id == locked).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, DateTime.UtcNow));
            await ctx.Trips.Where(t => t.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
            await ctx.Trips.Where(t => t.Id == done).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, OutingStates.Completed).SetProperty(t => t.CompletedAt, DateTime.UtcNow));
            ctx.TripEnquiries.Add(Enquiry(arranged, p[4], p[5], TripEnquiryKinds.Stay, TripEnquiryStatuses.ConfirmedByBoth));
            ctx.TripEnquiries.Add(Enquiry(arranged, p[4], p[5], TripEnquiryKinds.Taxi, TripEnquiryStatuses.BookedByTraveller));
            await ctx.SaveChangesAsync();
        }

        await RunAsync();

        foreach (var user in p.Take(5)) Assert.Empty(await RowsAsync(user));
    }

    [IntegrationFact]
    public async Task A_full_plan_takes_one_member_statement()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, OutingLimits.SeatsMax + 1);
            var trip = await PlanAsync(ctx, p[0], 14);
            foreach (var member in p.Skip(1))
                ctx.Set<TripMember>().Add(new TripMember
                {
                    Id = Guid.NewGuid(), TripId = trip, UserId = member, Status = TripMemberStatuses.Joined, InvitedByUserId = p[0],
                    InvitedAt = DateTime.UtcNow, InviteExpiresAt = DateTime.UtcNow.AddDays(1), JoinedAt = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            await ctx.SaveChangesAsync();
        }

        await using (var counting = Db.CreateCountingContext(out var counter))
        {
            await TripHeadsUpRunner.RunAsync(counting, new UnitOfWork(counting), new RecordingTripNotifier(), null, Morning, 200,
                NullLogger.Instance, CancellationToken.None);
            // Other tests' trips may be on the page too; each trip reads its members at most once.
            // @owner appears in the member statement only (EF may wrap the raw SQL in a SELECT of its own).
            var memberReads = counter.Commands.Count(c => c.Contains("\"TripMembers\" m", StringComparison.Ordinal)
                && c.Contains("@owner", StringComparison.Ordinal));
            var trips = counter.Commands.Count(c => c.Contains("\"MutedAt\"", StringComparison.Ordinal) && c.Contains("LIMIT 1", StringComparison.Ordinal));
            Assert.True(memberReads >= 1 && memberReads <= trips, $"{memberReads} member reads for {trips} trips");
        }
        foreach (var member in p.Skip(1)) Assert.Single(await RowsAsync(member));
    }

    // The claim keys carry the date; the push itself ends with the IST day it counts from.
    [IntegrationFact]
    public async Task A_moved_date_arms_again_and_a_push_ends_with_its_ist_day()
    {
        List<Guid> p;
        Guid trip;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 2);
            trip = await PlanAsync(ctx, p[0], 14);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1]]);
        }

        await RunAsync();
        await using (var ctx = CreateContext())
        {
            DateOnly start = Today.AddDays(13), end = Today.AddDays(15);
            await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.StartDate, start).SetProperty(t => t.EndDate, end));
        }
        await RunAsync();
        await RunAsync();

        var owner = await RowsAsync(p[0]);
        Assert.Equal(["Your trip is in 13 days", "Your trip is in 14 days"], owner.Select(n => n.Title).Order().ToArray());
        Assert.Equal(2, (await RowsAsync(p[1])).Count);

        await using var check = CreateContext();
        var key = $"ev:{owner[0].Id:N}";
        var payload = await check.OutboxMessages.AsNoTracking().Where(o => o.Key == key).Select(o => o.Payload).SingleAsync();
        var push = JsonSerializer.Deserialize<OutboxPushPayload>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(IstTime.IstMidnightUtc(Today.AddDays(1)), push.ExpiresAtUtc!.Value.ToUniversalTime());
    }

    // The owner's request and booking reach his Home card and trip page; a member gets neither, only "show the card".
    [IntegrationFact]
    public async Task Taxi_request_and_booking_show_to_the_owner_only_and_the_page_carries_money()
    {
        List<Guid> p;
        Guid trip, request = Guid.NewGuid(), ended;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 3);
            trip = await PlanAsync(ctx, p[0], 5);
            await BuddySeed.MembersAsync(ctx, trip, p[0], [p[1]]);
            ctx.Set<TaxiRequest>().Add(new TaxiRequest
            {
                Id = request, TripId = trip, TravellerUserId = p[0], Status = RequestStates.Booked, WantSightseeing = true,
                DispatchCityKey = 210000001, MatchToCityKey = 210000001, Seats = 4, Travellers = 2,
                DateFrom = Today.AddDays(5), DateTo = Today.AddDays(7), CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
            ctx.Set<TaxiBooking>().Add(new TaxiBooking
            {
                Id = Guid.NewGuid(), RequestId = request, OfferId = Guid.NewGuid(), TripId = trip, DriverListingId = Guid.NewGuid(),
                DriverUserId = p[2], TravellerUserId = p[0], Status = BookingStates.Booked, DriverName = "Ravi", TravellerName = "Asha",
                DateFrom = Today.AddDays(5), DateTo = Today.AddDays(7), BookedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        await using (var read = CreateContext())
        {
            var item = Assert.Single((await Reader(read).ReadAsync(p[0])).Items);
            Assert.Equal((ArrangeStates.Booked, ArrangeSources.Request, "Ravi"), (item.Taxi!.State, item.Taxi.Source, item.Taxi.Name));
            Assert.Equal(request, item.Taxi.RequestId);
            var theirs = Assert.Single((await Reader(read).ReadAsync(p[1])).Items);
            Assert.Null(theirs.Taxi);
        }

        await EndedWithMoneyAsync(p[0], p[1], 2);
        await using var ctx2 = CreateContext();
        ended = await ctx2.Trips.Where(t => t.OwnerUserId == p[0] && t.Id != trip).Select(t => t.Id).SingleAsync();
        var pages = new OutingReader(ctx2, SocialTestSeams.Limits(10, plus: true), new ConfigurationBuilder().Build(), TimeProvider.System);

        var ownerPage = (await pages.PageAsync(p[0], trip))!.Member!;
        Assert.True(ownerPage.Arrange!.Show);
        Assert.True(ownerPage.Arrange.CanRequestTaxi);
        Assert.Null(ownerPage.Money);
        var memberPage = (await pages.PageAsync(p[1], trip))!.Member!;
        Assert.True(memberPage.Arrange!.Show);
        Assert.Null(memberPage.Arrange.CanRequestTaxi);

        var owed = (await pages.PageAsync(p[0], ended))!.Member!;
        Assert.False(owed.Arrange!.Show);
        Assert.Equal((MoneyStates.Owed, 500, true), (owed.Money!.State, owed.Money.Amount!.Value, owed.Money.CanAdd));
        var owe = (await pages.PageAsync(p[1], ended))!.Member!.Money!;
        Assert.Equal((MoneyStates.Owe, 500, false), (owe.State, owe.Amount!.Value, owe.CanAdd));
    }

    private static NextUpReader Reader(ApplicationDbContext ctx)
        => new(ctx, new TripAccess(ctx), new TripLedger(ctx, NullLogger<TripLedger>.Instance), TimeProvider.System);

    private async Task EndedWithMoneyAsync(Guid owner, Guid member, int endedDaysAgo)
    {
        await using var ctx = CreateContext();
        var trip = await OutingSeed.PlanAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax, startInDays: -endedDaysAgo - 2, nights: 2);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        await BuddySeed.ExpensesAsync(ctx, trip, owner, 1, [owner, member]);
        await new TripLedger(ctx, NullLogger<TripLedger>.Instance).RefreshStateAsync(trip, [owner, member], null);
    }

    [IntegrationFact]
    public async Task Home_card_owner_and_member_views_and_money()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 3);
            var upcoming = await PlanAsync(ctx, p[0], 15);
            await BuddySeed.MembersAsync(ctx, upcoming, p[0], [p[1]]);
            await PlanAsync(ctx, p[0], 16);
        }
        await EndedWithMoneyAsync(p[0], p[1], 7);
        await EndedWithMoneyAsync(p[0], p[1], 8);

        await using var read = CreateContext();
        var owner = await Reader(read).ReadAsync(p[0]);
        Assert.Equal(["upcoming", "ended"], owner.Items.Select(i => i.Phase));
        Assert.Equal("none", owner.Items[0].Stay!.State);
        Assert.Equal("none", owner.Items[0].Taxi!.State);
        Assert.True(owner.Items[0].CanRequestTaxi);
        Assert.Equal(0, owner.Items[0].JoinRequests);
        Assert.Equal("owed", owner.Items[1].Money!.State);
        Assert.Null(owner.Items[1].Stay);

        var member = await Reader(read).ReadAsync(p[1]);
        Assert.Equal(["upcoming", "ended"], member.Items.Select(i => i.Phase));
        Assert.Null(member.Items[0].Stay);
        Assert.Null(member.Items[0].Taxi);
        Assert.Null(member.Items[0].JoinRequests);
        Assert.Null(member.Items[0].CanRequestTaxi);
        Assert.Equal("owe", member.Items[1].Money!.State);
        Assert.Equal(500, member.Items[1].Money!.Amount);
        Assert.False(member.Items[1].Money!.CanAdd);
        Assert.Empty((await Reader(read).ReadAsync(p[2])).Items);

        // A block between the member and the owner takes both cards away.
        read.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = p[0], BlockedId = p[1], CreatedAt = DateTime.UtcNow });
        await read.SaveChangesAsync();
        Assert.Empty((await Reader(read).ReadAsync(p[1])).Items);
    }

    [IntegrationFact]
    public async Task Home_card_statements_do_not_grow_with_trips_or_members()
    {
        List<Guid> p;
        await using (var ctx = CreateContext())
        {
            p = await BuddySeed.UsersAsync(ctx, 6);
            var one = await PlanAsync(ctx, p[0], 5);
            await BuddySeed.MembersAsync(ctx, one, p[0], [p[1]]);
        }
        await EndedWithMoneyAsync(p[0], p[1], 2);
        var small = await CountAsync(p[0]);

        await using (var ctx = CreateContext())
            for (var i = 0; i < 3; i++)
            {
                var trip = await PlanAsync(ctx, p[0], 6 + i);
                await BuddySeed.MembersAsync(ctx, trip, p[0], p.Skip(1));
            }
        await EndedWithMoneyAsync(p[0], p[2], 3);

        Assert.Equal(small, await CountAsync(p[0]));
    }

    private async Task<int> CountAsync(Guid me)
    {
        await using var ctx = Db.CreateCountingContext(out var counter);
        await Reader(ctx).ReadAsync(me);
        return counter.Count;
    }

    // The new queries can be served by indexes: with sequential scans priced out, none is left on Trips.
    [IntegrationFact]
    public async Task Heads_up_and_home_queries_need_no_scan_of_trips()
    {
        await using var ctx = CreateContext();
        await ctx.Database.OpenConnectionAsync();
        var values = new Dictionary<string, string>
        {
            ["@from"] = $"DATE '{Today.AddDays(5):yyyy-MM-dd}'", ["@to"] = $"DATE '{Today.AddDays(15):yyyy-MM-dd}'",
            ["@second"] = $"DATE '{Today.AddDays(7):yyyy-MM-dd}'", ["@createdBefore"] = "now()", ["@after"] = "NULL", ["@take"] = "200",
            ["@me"] = $"'{Guid.NewGuid()}'::uuid", ["@today"] = $"DATE '{Today:yyyy-MM-dd}'",
            ["@horizon"] = $"DATE '{Today.AddDays(15):yyyy-MM-dd}'", ["@endedFrom"] = $"DATE '{Today.AddDays(-7):yyyy-MM-dd}'",
            ["@recent"] = "(now() - interval '60 days')",
        };
        foreach (var sql in new[] { TripHeadsUpRunner.CandidatesSql, NextUpReader.TripsSql })
        {
            var bound = Regex.Replace(sql, "@[A-Za-z]+", m => values.TryGetValue(m.Value, out var v) ? v : m.Value);
            await using var command = ctx.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SET enable_seqscan = off; EXPLAIN " + bound;
            var plan = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                do
                {
                    while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
                }
                while (await reader.NextResultAsync());
            Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on \"Trips\"") || line.Contains("Seq Scan on Trips"));
        }
        await ctx.Database.ExecuteSqlRawAsync("SET enable_seqscan = on");
    }
}
