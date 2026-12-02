using RentNearBy.Core.Models;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.StayRing;
using RentNearBy.Core.Models.StayRing;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.StayRing;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.StayRing;

// Written for a real PostgreSQL (Category=Integration): skipped without one. The stay ring end to end through the real create
// handler, the ring end pass, the answer route and the delivery store.
[Trait("Category", "Integration")]
public class StayRingIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class NoSignal : IOutboxSignal
    {
        public int Wakes { get; private set; }
        public void Wake() => Wakes++;
    }

    // The seeded plan starts in 10 days with 2 nights; the ask covers both nights.
    private static CreateTripEnquiryRequest Ask(Guid stay)
    {
        var checkIn = IstTime.TodayIst(DateTime.UtcNow).AddDays(10);
        return new() { Kind = TripEnquiryKinds.Stay, CheckIn = checkIn, CheckOut = checkIn.AddDays(2), ListingIds = [stay], StepKey = TripStayDates.StepKey };
    }

    private static async Task<(Guid Seeker, Guid Host, Guid Stay, Guid Trip)> SetupAsync(JourneyHarness h, string host = "Host")
    {
        var seeker = await h.AddSeekerAsync("Priya Sharma");
        var owner = await h.AddStayOwnerAsync(host);
        var stay = await h.AddStayAsync(owner, "Pine View Stay");
        var trip = await h.AddPlanAsync(seeker, 3);
        return (seeker, owner, stay, trip);
    }


    private async Task<Guid> AskOneAsync(JourneyHarness h, Guid trip, Guid seeker, Guid stay)
    {
        var result = await h.AskAsync(trip, seeker, Ask(stay));
        Assert.Equal(201, StatusOf(result));
        return Assert.Single(DataOf<TripEnquiryBatchDto>(result).Items).Id;
    }

    private async Task<OutboxMessage?> RowAsync(string key)
    {
        await using var read = Db.CreateContext();
        return await read.OutboxMessages.AsNoTracking().SingleOrDefaultAsync(o => o.Key == key);
    }

    // Use cases 1, 2, 14: the ring and the missed ring are written with the enquiry. FIX-1: the "new enquiry" inbox row stays, but its
    // phone push is not sent next to the ring (it reached the phone first and the ring never alerted).
    [IntegrationFact]
    public async Task New_enquiry_rings_the_stay_owner_in_the_same_transaction()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);

        var ring = await RowAsync(StayRingPushKinds.RingKey(id));
        var missed = await RowAsync(StayRingPushKinds.MissedKey(id));
        Assert.NotNull(ring);
        Assert.NotNull(missed);
        Assert.Null(await RowAsync($"enq:{id:N}:new"));
        await using (var inbox = Db.CreateContext())
            Assert.True(await inbox.NotificationEvents.AsNoTracking().AnyAsync(n => n.TargetUserId == host && n.Type == NotificationTypes.TripEnquiryReceived));
        var push = JsonSerializer.Deserialize<OutboxPushPayload>(ring!.Payload, Json)!;
        Assert.Equal(host, push.UserId);
        Assert.Equal(NotificationTypes.StayEnquiryRing, push.Kind);
        Assert.Equal("Priya", push.Data!["guestName"]);
        Assert.Equal("Pine View Stay", push.Data["stayName"]);
        Assert.DoesNotContain(push.Data.Values, v => v.Contains(seeker.ToString("D")));
        Assert.InRange((missed!.NextAttemptAt - ring.NextAttemptAt).TotalSeconds, 299, 301);

        await using var read = Db.CreateContext();
        var row = await read.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal(TripEnquiryStatuses.Asked, row.Status);
    }

    // Use case 15: the switch off writes no ring; the enquiry and its normal push are unchanged.
    [IntegrationFact]
    public async Task Switch_off_writes_no_ring_and_the_enquiry_is_as_before()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        await using (var s = h.NewScope())
        {
            var put = await StayRingHandlers.PutSettings(new UpdateStayRingRequest { RingOn = false }, Principal(host), s.Db, CancellationToken.None);
            Assert.Equal(200, StatusOf(put));
            Assert.False(DataOf<StayRingSettingsDto>(put).RingOn);
            Assert.False(DataOf<StayRingSettingsDto>(put).CanRing);
        }
        var id = await AskOneAsync(h, trip, seeker, stay);
        Assert.Null(await RowAsync(StayRingPushKinds.RingKey(id)));
        Assert.Null(await RowAsync(StayRingPushKinds.MissedKey(id)));
        Assert.NotNull(await RowAsync($"enq:{id:N}:new"));
    }

    [IntegrationFact]
    public async Task Settings_default_on_and_put_needs_a_value()
    {
        await using var h = new JourneyHarness(Db);
        var (_, host, _, _) = await SetupAsync(h);
        await using var s = h.NewScope();
        var get = await StayRingHandlers.GetSettings(Principal(host), s.Db, CancellationToken.None);
        Assert.True(DataOf<StayRingSettingsDto>(get).RingOn);
        Assert.True(DataOf<StayRingSettingsDto>(get).StayLive);
        Assert.Equal(400, StatusOf(await StayRingHandlers.PutSettings(new UpdateStayRingRequest(), Principal(host), s.Db, CancellationToken.None)));
        var stranger = await h.AddStayOwnerAsync("No stay");
        Assert.Equal(404, StatusOf(await StayRingHandlers.GetSettings(Principal(stranger), s.Db, CancellationToken.None)));
    }

    // Use case 7: the owner answers from Enquiries (any device): the pass ends the ring once and cancels the missed ring.
    [IntegrationFact]
    public async Task Answer_from_enquiries_ends_the_ring_once_and_cancels_the_missed_ring()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        var offer = await h.SendOfferAsync(id, host, new SendTripOfferRequest
        {
            CheckIn = h.Start, CheckOut = h.Start.AddDays(2),
            Lines = [new TripOfferLine { RoomName = "Deluxe", Units = 1, Guests = 2, PricePerNight = 2000 }],
        });
        Assert.Equal(201, StatusOf(offer));

        await using (var c = Db.CreateContext()) await StayRingEndPass.RunOnceAsync(c, DateTime.UtcNow, CancellationToken.None);
        await using (var c = Db.CreateContext()) await StayRingEndPass.RunOnceAsync(c, DateTime.UtcNow, CancellationToken.None);

        Assert.NotNull((await RowAsync(StayRingPushKinds.MissedKey(id)))!.PublishedAt);
        var end = await RowAsync(StayRingPushKinds.RingEndKey(id));
        Assert.NotNull(end);
        var push = JsonSerializer.Deserialize<OutboxPushPayload>(end!.Payload, Json)!;
        Assert.Equal(StayRingEndReasons.Answered, push.Data!["reason"]);
        Assert.Equal(host, push.UserId);
    }

    // Use case 8: the enquiry closes (expired or withdrawn): the ring ends with reason Closed.
    [IntegrationFact]
    public async Task Closed_enquiry_ends_the_ring_as_closed()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, _, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        await using (var w = Db.CreateContext())
            await w.TripEnquiries.Where(e => e.Id == id).ExecuteUpdateAsync(e => e.SetProperty(x => x.Status, TripEnquiryStatuses.Expired));

        await using (var c = Db.CreateContext()) await StayRingEndPass.RunOnceAsync(c, DateTime.UtcNow, CancellationToken.None);
        var end = JsonSerializer.Deserialize<OutboxPushPayload>((await RowAsync(StayRingPushKinds.RingEndKey(id)))!.Payload, Json)!;
        Assert.Equal(StayRingEndReasons.Closed, end.Data!["reason"]);
    }

    // Use case 3/9: an enquiry still Asked keeps ringing: the pass leaves it, so the missed ring stays due.
    [IntegrationFact]
    public async Task Unanswered_ring_keeps_its_missed_ring_due()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, _, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        await using (var c = Db.CreateContext()) await StayRingEndPass.RunOnceAsync(c, DateTime.UtcNow, CancellationToken.None);
        Assert.Null((await RowAsync(StayRingPushKinds.MissedKey(id)))!.PublishedAt);
        Assert.Null(await RowAsync(StayRingPushKinds.RingEndKey(id)));
    }

    // Use cases 5, 6: Accept/Decline cancel the missed ring and stop the other devices; the enquiry is exactly as before.
    [IntegrationTheory]
    [InlineData(StayRingEndReasons.Accepted)]
    [InlineData(StayRingEndReasons.Declined)]
    public async Task Ring_buttons_never_change_the_enquiry(string outcome)
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        TripEnquiry before;
        await using (var read = Db.CreateContext()) before = await read.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == id);

        var signal = new NoSignal();
        await using (var s = h.NewScope())
        {
            var result = await StayRingHandlers.Answer(id, new StayRingAnswerRequest { Outcome = outcome, DeviceToken = "tok-answering" },
                Principal(host), s.Http, s.Db, h.RateLimit, signal, CancellationToken.None);
            Assert.Equal(204, StatusOf(result));
        }

        Assert.NotNull((await RowAsync(StayRingPushKinds.MissedKey(id)))!.PublishedAt);
        await using var after = Db.CreateContext();
        var row = await after.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal(TripEnquiryStatuses.Asked, row.Status);
        Assert.Equal(before.UpdatedAt, row.UpdatedAt);
        Assert.Equal(before.ExpiresAt, row.ExpiresAt);
        var prefix = StayRingPushKinds.RingEndKey(id) + ":";
        var end = await after.OutboxMessages.AsNoTracking().SingleAsync(o => o.Key.StartsWith(prefix));
        var push = JsonSerializer.Deserialize<OutboxPushPayload>(end.Payload, Json)!;
        Assert.Equal("tok-answering", push.ExceptToken);
        Assert.Equal(outcome, push.Data!["reason"]);
        Assert.Equal(1, signal.Wakes);
    }

    [IntegrationFact]
    public async Task Answer_refuses_a_bad_outcome_another_owner_and_an_unknown_enquiry()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        var other = await h.AddStayOwnerAsync("Other");
        await using var s = h.NewScope();
        var signal = new NoSignal();
        Assert.Equal(400, StatusOf(await StayRingHandlers.Answer(id, new StayRingAnswerRequest { Outcome = "Answered" }, Principal(host), s.Http, s.Db, h.RateLimit, signal, CancellationToken.None)));
        Assert.Equal(403, StatusOf(await StayRingHandlers.Answer(id, new StayRingAnswerRequest { Outcome = "Accepted" }, Principal(other), s.Http, s.Db, h.RateLimit, signal, CancellationToken.None)));
        Assert.Equal(404, StatusOf(await StayRingHandlers.Answer(Guid.NewGuid(), new StayRingAnswerRequest { Outcome = "Accepted" }, Principal(host), s.Http, s.Db, h.RateLimit, signal, CancellationToken.None)));
        Assert.Null((await RowAsync(StayRingPushKinds.MissedKey(id)))!.PublishedAt);
    }

    // Delivery check: a live Asked enquiry rings; answered, switch off or another role does not.
    [IntegrationFact]
    public async Task Delivery_store_knows_which_stay_rings_ended()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var live = await AskOneAsync(h, trip, seeker, stay);
        await using var services = new ServiceCollection().AddScoped(_ => Db.CreateContext()).BuildServiceProvider();
        var store = new PushDeliveryStore(services.GetRequiredService<IServiceScopeFactory>());

        Assert.Empty(await store.GetEndedStayRingsAsync([live], CancellationToken.None));
        Assert.Equal(new[] { Guid.Empty }, (await store.GetEndedStayRingsAsync([Guid.Empty], CancellationToken.None)).ToArray());

        await using (var w = Db.CreateContext())
            await w.StayListings.Where(x => x.Id == stay).ExecuteUpdateAsync(x => x.SetProperty(y => y.EnquiryRingOn, false));
        Assert.Equal(new[] { live }, (await store.GetEndedStayRingsAsync([live], CancellationToken.None)).ToArray());
    }

    // V-TS-2: the traveller adds the next night to an Asked enquiry. A still unsent missed ring is moved and covers the re-ring, so
    // the visible "updated nights" push stays off; a missed ring already sent cannot cover it, so the visible push goes out.
    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Re_ring_sends_the_updated_nights_push_when_the_missed_ring_was_already_sent(bool missedSent)
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync("Priya Sharma");
        var host = await h.AddStayOwnerAsync("Host");
        var stay = await h.AddStayAsync(host, "Pine View Stay");
        var trip = await h.AddPlanAsync(seeker, 4);
        var first = await h.AskAsync(trip, seeker, new CreateTripEnquiryRequest
        {
            Kind = TripEnquiryKinds.Stay, CheckIn = h.Start, CheckOut = h.Start.AddDays(1), ListingIds = [stay], StepKey = TripStayDates.StepKey,
        });
        Assert.Equal(201, StatusOf(first));
        var id = Assert.Single(DataOf<TripEnquiryBatchDto>(first).Items).Id;
        if (missedSent)
            await using (var w = Db.CreateContext())
                await w.OutboxMessages.Where(o => o.Key == StayRingPushKinds.MissedKey(id))
                    .ExecuteUpdateAsync(o => o.SetProperty(x => x.PublishedAt, DateTime.UtcNow));

        var next = await h.AskAsync(trip, seeker, new CreateTripEnquiryRequest
        {
            Kind = TripEnquiryKinds.Stay, CheckIn = h.Start.AddDays(1), CheckOut = h.Start.AddDays(2), ListingIds = [stay], StepKey = TripStayDates.StepKey,
        });
        Assert.True(StatusOf(next) is 200 or 201);
        Assert.Equal(id, Assert.Single(DataOf<TripEnquiryBatchDto>(next).Items).Id);

        await using var read = Db.CreateContext();
        var ringPrefix = StayRingPushKinds.RingKey(id) + ":";
        Assert.True(await read.OutboxMessages.AsNoTracking().AnyAsync(o => o.Key.StartsWith(ringPrefix)));
        var updPrefix = $"enq:{id:N}:upd:";
        Assert.Equal(missedSent, await read.OutboxMessages.AsNoTracking().AnyAsync(o => o.Key.StartsWith(updPrefix)));
        var missed = await read.OutboxMessages.AsNoTracking().SingleAsync(o => o.Key == StayRingPushKinds.MissedKey(id));
        Assert.Equal(missedSent, missed.PublishedAt != null);
    }

    // R2-7: a re-ring rewrites the pending missed ring from the new nights; the owner who never answers is told the nights he was rung for.
    [IntegrationFact]
    public async Task Re_ring_rewrites_the_pending_missed_ring_with_the_new_nights()
    {
        await using var h = new JourneyHarness(Db);
        var seeker = await h.AddSeekerAsync("Priya Sharma");
        var host = await h.AddStayOwnerAsync("Host");
        var stay = await h.AddStayAsync(host, "Pine View Stay");
        var trip = await h.AddPlanAsync(seeker, 4);
        var first = await h.AskAsync(trip, seeker, new CreateTripEnquiryRequest
        {
            Kind = TripEnquiryKinds.Stay, CheckIn = h.Start, CheckOut = h.Start.AddDays(1), ListingIds = [stay], StepKey = TripStayDates.StepKey,
        });
        Assert.Equal(201, StatusOf(first));
        var id = Assert.Single(DataOf<TripEnquiryBatchDto>(first).Items).Id;
        var oldLine = StayRingPayload.DatesLine(h.Start, h.Start.AddDays(1));
        var before = JsonSerializer.Deserialize<OutboxPushPayload>((await RowAsync(StayRingPushKinds.MissedKey(id)))!.Payload, Json)!;
        Assert.Contains(oldLine, before.Body);

        var next = await h.AskAsync(trip, seeker, new CreateTripEnquiryRequest
        {
            Kind = TripEnquiryKinds.Stay, CheckIn = h.Start.AddDays(1), CheckOut = h.Start.AddDays(2), ListingIds = [stay], StepKey = TripStayDates.StepKey,
        });
        Assert.True(StatusOf(next) is 200 or 201);

        await using var read = Db.CreateContext();
        var row = await read.TripEnquiries.AsNoTracking().SingleAsync(e => e.Id == id);
        var newLine = StayRingPayload.DatesLine(row.CheckIn, row.CheckOut);
        Assert.NotEqual(oldLine, newLine);
        var ringPrefix = StayRingPushKinds.RingKey(id) + ":";
        var reRing = JsonSerializer.Deserialize<OutboxPushPayload>(
            (await read.OutboxMessages.AsNoTracking().SingleAsync(o => o.Key.StartsWith(ringPrefix))).Payload, Json)!;
        var missedRow = await read.OutboxMessages.AsNoTracking().SingleAsync(o => o.Key == StayRingPushKinds.MissedKey(id));
        Assert.Null(missedRow.PublishedAt);
        var missed = JsonSerializer.Deserialize<OutboxPushPayload>(missedRow.Payload, Json)!;
        Assert.Equal(StayRingPayload.MissedTitle, missed.Title);
        Assert.Contains(newLine, missed.Body);
        Assert.DoesNotContain(oldLine, missed.Body);
        Assert.Equal(NotificationTypes.StayEnquiryRingMissed, missed.Kind);
        Assert.InRange((row.ExpiresAt - missed.ExpiresAtUtc!.Value).Duration().TotalSeconds, 0, 1);
        Assert.Equal(id.ToString("D"), missed.Data!["enquiryId"]);
        Assert.Equal(host, missed.UserId);
        Assert.InRange((missedRow.NextAttemptAt - reRing.ExpiresAtUtc!.Value).Duration().TotalSeconds, 0, 1);
    }

    // Use case 16: role change / suspend end every live ring of the owner (reason Closed) and cancel the missed rings.
    [IntegrationFact]
    public async Task Ending_live_rings_of_an_owner_cancels_the_missed_rings()
    {
        await using var h = new JourneyHarness(Db);
        var (seeker, host, stay, trip) = await SetupAsync(h);
        var id = await AskOneAsync(h, trip, seeker, stay);
        await using (var c = Db.CreateContext())
        {
            await using var tx = await c.Database.BeginTransactionAsync();
            Assert.Equal(1, await StayRingWriter.EndLiveRingsOfOwnerAsync(c, host, DateTime.UtcNow));
            await c.SaveChangesAsync();
            await tx.CommitAsync();
        }
        Assert.NotNull((await RowAsync(StayRingPushKinds.MissedKey(id)))!.PublishedAt);
        var end = JsonSerializer.Deserialize<OutboxPushPayload>((await RowAsync(StayRingPushKinds.RingEndKey(id)))!.Payload, Json)!;
        Assert.Equal(StayRingEndReasons.Closed, end.Data!["reason"]);
    }
}
