using System.Text.Json;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// The one rule of "stay and taxi arranged" (push, Home card, trip page), the money of an ended plan and the Home order.
public class TripArrangeRulesTests
{
    private static readonly DateOnly Today = new(2026, 11, 27);
    private static readonly Guid Me = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Aman = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Neha = Guid.Parse("33333333-3333-4333-8333-333333333333");

    private static TripEnquiry Row(string kind, string status, string name = "Hill View") => new()
    {
        Id = Guid.NewGuid(), Kind = kind, Status = status, ListingName = name, UpdatedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static TripTaxiRequestSummary Request(string state, string? booking = null)
        => new(Guid.NewGuid(), state, "x", 1, booking is null
            ? null
            : new TripTaxiBookingSummary(Guid.NewGuid(), booking, Today, Today, "Rakesh Singh", "Ertiga", 6, "Nainital"));

    public static TheoryData<string, string> EveryStatus()
    {
        var data = new TheoryData<string, string>();
        foreach (var status in TripEnquiryStatuses.All)
        {
            var state = status switch
            {
                TripEnquiryStatuses.ConfirmedByBoth or TripEnquiryStatuses.BookedByTraveller => ArrangeStates.Booked,
                TripEnquiryStatuses.Offered or TripEnquiryStatuses.FareSent => ArrangeStates.Offered,
                TripEnquiryStatuses.Asked or TripEnquiryStatuses.Countered => ArrangeStates.Asked,
                _ => ArrangeStates.None,
            };
            data.Add(status, state);
        }
        return data;
    }

    // Booked by either side, asked, offered; cancelled, expired, declined, not available, failed and closed are "none".
    [Theory]
    [MemberData(nameof(EveryStatus))]
    public void Every_enquiry_status_has_one_answer_for_stay_and_legacy_taxi(string status, string state)
    {
        Assert.Equal(state, TripArrangeRules.Stay([Row(TripEnquiryKinds.Stay, status)]).State);
        Assert.Equal(state, TripArrangeRules.Taxi([Row(TripEnquiryKinds.Taxi, status)], null).State);
        // The page asks the database "owner has any" with the open statuses: exactly the ones that are not "none".
        Assert.Equal(state != ArrangeStates.None, TripEnquiryStatuses.Open.Contains(status));
    }

    [Fact]
    public void The_best_row_wins_and_kinds_do_not_mix()
    {
        var booked = Row(TripEnquiryKinds.Stay, TripEnquiryStatuses.ConfirmedByBoth, "Deodar");
        var part = TripArrangeRules.Stay([Row(TripEnquiryKinds.Stay, TripEnquiryStatuses.Asked), booked]);
        Assert.Equal((ArrangeStates.Booked, ArrangeSources.Enquiry, "Deodar"), (part.State, part.Source, part.Name));
        Assert.Equal(booked.Id, part.EnquiryId);
        Assert.False(part.Missing);
        Assert.Equal(ArrangePart.Nothing, TripArrangeRules.Stay([Row(TripEnquiryKinds.Taxi, TripEnquiryStatuses.Asked)]));
        Assert.Equal(ArrangePart.Nothing, TripArrangeRules.Taxi([booked], null));
    }

    [Theory]
    [InlineData(RequestStates.Open, null, ArrangeStates.Asked, ArrangeSources.Request)]
    [InlineData(RequestStates.Collecting, null, ArrangeStates.Asked, ArrangeSources.Request)]
    [InlineData(RequestStates.Selected, null, ArrangeStates.Asked, ArrangeSources.Request)]
    [InlineData(RequestStates.Booked, BookingStates.Booked, ArrangeStates.Booked, ArrangeSources.Request)]
    [InlineData(RequestStates.InProgress, BookingStates.InProgress, ArrangeStates.Booked, ArrangeSources.Request)]
    [InlineData(RequestStates.Completed, BookingStates.Completed, ArrangeStates.Booked, ArrangeSources.Request)]
    [InlineData(RequestStates.Cancelled, BookingStates.Cancelled, ArrangeStates.None, null)]
    [InlineData(RequestStates.Cancelled, null, ArrangeStates.None, null)]
    public void The_new_taxi_request_decides_first(string state, string? booking, string expected, string? source)
    {
        var part = TripArrangeRules.Taxi([], Request(state, booking));
        Assert.Equal((expected, source), (part.State, part.Source));
        if (expected == ArrangeStates.Booked) Assert.Equal("Rakesh Singh", part.Name);
    }

    [Fact]
    public void A_dead_request_falls_back_to_the_old_rows()
        => Assert.Equal(ArrangeStates.Booked, TripArrangeRules.Taxi(
            [Row(TripEnquiryKinds.Taxi, TripEnquiryStatuses.BookedByTraveller)], Request(RequestStates.Cancelled)).State);

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(12, false, true)]
    [InlineData(13, false, false)]
    [InlineData(13, true, true)]
    public void Request_only_up_to_a_full_party_but_a_running_one_stays(int going, bool active, bool expected)
        => Assert.Equal(expected, TripArrangeRules.CanRequestTaxi(going, active));

    // offset = start day minus today; end = start + 2.
    [Theory]
    [InlineData(16, false, false, false)]
    [InlineData(15, false, false, true)]
    [InlineData(1, false, false, true)]
    [InlineData(0, false, false, true)]
    [InlineData(-2, false, false, true)]
    [InlineData(-3, false, false, false)]
    [InlineData(40, true, false, false)]
    [InlineData(40, true, true, true)]
    public void Card_shown_from_15_days_to_the_end(int offset, bool ownerHasAny, bool isOwner, bool expected)
        => Assert.Equal(expected, TripArrangeRules.Shown(OutingKinds.Plan, OutingDateModes.Exact, Today.AddDays(offset),
            Today.AddDays(offset + 2), completed: false, Today, isOwner, ownerHasAny));

    [Theory]
    [InlineData(60, false, true, false)]
    [InlineData(16, true, false, false)]
    [InlineData(15, true, false, true)]
    [InlineData(1, true, false, true)]
    [InlineData(60, true, true, true)]
    [InlineData(60, false, true, false)]
    [InlineData(60, false, false, false)]
    public void Rough_plan_shows_only_within_15_days_of_its_window(int daysToWindow, bool ownerHasAny, bool isOwner, bool expected)
        => Assert.Equal(expected && (daysToWindow <= 15 || (isOwner && ownerHasAny)), TripArrangeRules.Shown(OutingKinds.Plan,
            OutingDateModes.Rough, null, null, false, Today, isOwner, ownerHasAny, Today.AddDays(daysToWindow)));

    [Fact]
    public void No_exact_date_shows_and_completed_hides()
    {
        Assert.True(TripArrangeRules.Shown(OutingKinds.Plan, OutingDateModes.Rough, null, null, false, Today, false, false));
        Assert.False(TripArrangeRules.Shown(OutingKinds.Plan, OutingDateModes.Rough, null, null, false, Today, false, false, Today.AddDays(60)));
        Assert.False(TripArrangeRules.Shown(OutingKinds.Plan, OutingDateModes.Exact, Today, Today, true, Today, true, true));
        Assert.False(TripArrangeRules.Shown(OutingKinds.Event, null, Today.AddDays(16), Today.AddDays(16), false, Today, false, false));
        Assert.True(TripArrangeRules.Shown(OutingKinds.Event, null, Today.AddDays(15), Today.AddDays(15), false, Today, false, false));
    }

    // ------------------------------------------------------------------------------------------------------ push words

    private static readonly ArrangePart None = ArrangePart.Nothing;
    private static readonly ArrangePart Asked = new(ArrangeStates.Asked);
    private static readonly ArrangePart Offered = new(ArrangeStates.Offered);
    private static readonly ArrangePart Booked = new(ArrangeStates.Booked);

    [Fact]
    public void Owner_bodies_name_only_what_is_missing()
    {
        Assert.Equal("Find your stay and taxi.", TripReminderNotifications.FirstOwnerBody(None, None));
        Assert.Equal("Find your stay.", TripReminderNotifications.FirstOwnerBody(None, Booked));
        Assert.Equal("Find your taxi. Waiting for your stay.", TripReminderNotifications.FirstOwnerBody(Asked, None));
        Assert.Equal("Waiting for your stay and taxi.", TripReminderNotifications.FirstOwnerBody(Offered, Asked));
        Assert.Null(TripReminderNotifications.FirstOwnerBody(Booked, Booked));

        Assert.Equal("Stay and taxi not picked yet.", TripReminderNotifications.StillMissingBody(None, None));
        Assert.Equal("Taxi not picked yet.", TripReminderNotifications.StillMissingBody(Booked, None));
        Assert.Equal("Stay not picked yet. Waiting for your taxi.", TripReminderNotifications.StillMissingBody(None, Asked));
        Assert.Null(TripReminderNotifications.StillMissingBody(Booked, Booked));
    }

    [Fact]
    public void HeadsUp_event_taxi_only()
    {
        Assert.Equal("Find your taxi.", TripReminderNotifications.FirstOwnerBody(null, None));
        Assert.Equal("Taxi not picked yet.", TripReminderNotifications.StillMissingBody(null, None));
        Assert.Null(TripReminderNotifications.FirstOwnerBody(null, Booked));
        Assert.Equal("Find your taxi.", TripReminderNotifications.MemberFirstBody(true));
        Assert.Equal("Find your stay and taxi.", TripReminderNotifications.MemberFirstBody(false));
        Assert.Equal("Your event is in 9 days", TripReminderNotifications.FirstTitle(true, 9));
        Assert.Equal("Your trip is in 15 days", TripReminderNotifications.FirstTitle(false, 15));
        Assert.Equal("7 days to go", TripReminderNotifications.SecondTitle(7));
    }

    // The 3 day owner body: what is missing, else the old line. Only the owner's own enquiries count.
    [Fact]
    public void Three_day_owner_body()
    {
        var stay = Row(TripEnquiryKinds.Stay, TripEnquiryStatuses.ConfirmedByBoth);
        stay.TravellerUserId = Me;
        var others = Row(TripEnquiryKinds.Taxi, TripEnquiryStatuses.BookedByTraveller);
        others.TravellerUserId = Aman;

        Assert.Equal("Taxi not picked yet.", TripTimerService.OwnerStartsInBody(false, Me, [stay, others], null));
        Assert.Equal("Check your taxi and stay.",
            TripTimerService.OwnerStartsInBody(false, Me, [stay], Request(RequestStates.Booked, BookingStates.Booked)));
        Assert.Equal("Taxi not picked yet.", TripTimerService.OwnerStartsInBody(true, Me, [], null));
        Assert.Equal(" Add your expenses as you go.", TripReminderNotifications.TodayExpensesLine);
    }

    // ---------------------------------------------------------------------------------------------------------- money

    private static TripLedgerSnapshot Ledger(
        int expenses, IReadOnlyList<TripLedgerOpenRow>? open = null, IReadOnlyList<TripLedgerPaymentRow>? payments = null)
        => new(Guid.NewGuid(), 1, expenses, 100, [], payments ?? [], open ?? [], false, 0, 0, 0, null, null);

    private static TripLedgerPaymentRow Said(Guid from, Guid to, int amount)
        => new(Guid.NewGuid(), from, to, amount, PaymentStates.SaidPaid, new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc), null, null, null);

    private static readonly Dictionary<Guid, string> Names = new() { [Aman] = "Aman Rawat", [Neha] = "Neha" };

    [Fact]
    public void Money_first_match_is_owe_then_confirm_then_owed()
    {
        var owe = MoneyStateRules.Of(Ledger(2, [new(Me, Aman, 450, null), new(Neha, Me, 90, null)], [Said(Neha, Me, 10)]), Me);
        Assert.Equal((MoneyStates.Owe, 450), (owe.State, owe.Amount));
        var dto = MoneyStateRules.Dto(owe, Names, false, false);
        Assert.Equal((450, 1, "Aman"), (dto.Amount!.Value, dto.People!.Value, dto.Name));

        var confirm = MoneyStateRules.Of(Ledger(2, [new(Neha, Me, 90, null)], [Said(Aman, Me, 300)]), Me);
        Assert.Equal((MoneyStates.Confirm, 300), (confirm.State, confirm.Amount));

        var owed = MoneyStateRules.Of(Ledger(2, [new(Aman, Me, 500, null), new(Neha, Me, 400, null)]), Me);
        var many = MoneyStateRules.Dto(owed, Names, false, true);
        Assert.Equal((MoneyStates.Owed, 900, 2), (many.State, many.Amount!.Value, many.People!.Value));
        Assert.Null(many.Name);
    }

    [Fact]
    public void Money_settled_and_none_carry_no_amount()
    {
        var settled = MoneyStateRules.Of(Ledger(2), Me);
        Assert.Equal(MoneyStates.Settled, settled.State);
        Assert.False(settled.IsOpen);
        Assert.Equal(MoneyStates.None, MoneyStateRules.Of(Ledger(0), Me).State);
        var json = JsonSerializer.Serialize(MoneyStateRules.Dto(settled, Names, true, false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("{\"state\":\"settled\",\"frozen\":true,\"canAdd\":false}", json);
    }

    [Fact]
    public void Money_sent_and_not_confirmed_is_waiting_and_not_open()
    {
        var waiting = MoneyStateRules.Of(Ledger(2, null, [Said(Me, Aman, 200)]), Me);
        Assert.Equal(MoneyStates.Waiting, waiting.State);
        Assert.False(waiting.IsOpen);
        var dto = MoneyStateRules.Dto(waiting, Names, false, false);
        Assert.Null(dto.Amount);
        Assert.Null(dto.People);
    }

    // The page reads "has the owner anything" in SQL: it must count exactly the statuses the rule counts.
    [Fact]
    public void The_page_flag_counts_the_statuses_of_the_rule()
        => Assert.Equal(
            TripEnquiryStatuses.Open.Order(),
            TripArrangeRules.BookedStatuses.Concat(TripArrangeRules.OfferedStatuses).Concat(TripArrangeRules.AskedStatuses).Order());

    // ------------------------------------------------------------------------------------------------------ Home order

    private static NextUpItemDto Item(string phase, int start, int? end = null, DateTime? at = null) => new()
    {
        TripId = Guid.NewGuid(), Phase = phase, StartDate = Today.AddDays(start), EndDate = Today.AddDays(end ?? start), EventAt = at,
    };

    [Fact]
    public void Home_order_is_running_upcoming_ended_and_at_most_two()
    {
        var ranOld = Item(NextUpPhases.Running, -2, 1);
        var ranNew = Item(NextUpPhases.Running, -1, 1);
        var soonLate = Item(NextUpPhases.Upcoming, 3, at: new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc));
        var soonEarly = Item(NextUpPhases.Upcoming, 3, at: new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc));
        var later = Item(NextUpPhases.Upcoming, 12);
        var endedOld = Item(NextUpPhases.Ended, -9, -6);
        var endedNew = Item(NextUpPhases.Ended, -5, -2);

        var ordered = NextUpRules.Order([endedOld, later, soonLate, ranNew, endedNew, soonEarly, ranOld]);
        Assert.Equal([ranOld.TripId, ranNew.TripId], ordered.Select(i => i.TripId));
        Assert.Equal([soonEarly.TripId, soonLate.TripId], NextUpRules.Order([endedOld, later, soonLate, soonEarly]).Select(i => i.TripId));
        Assert.Equal([endedNew.TripId, endedOld.TripId], NextUpRules.Order([endedOld, endedNew]).Select(i => i.TripId));
    }

    [Fact]
    public void Home_day_fields_per_phase()
    {
        var upcoming = Item(NextUpPhases.Upcoming, 15);
        NextUpRules.Days(upcoming, Today);
        Assert.Equal(15, upcoming.DaysLeft);
        Assert.Null(upcoming.DayNumber);
        var running = Item(NextUpPhases.Running, -1, 1);
        NextUpRules.Days(running, Today);
        Assert.Null(running.DaysLeft);
        Assert.Equal(2, running.DayNumber);
        Assert.Equal(3, running.TotalDays);
        var ended = Item(NextUpPhases.Ended, -5, -2);
        NextUpRules.Days(ended, Today);
        Assert.Null(ended.DaysLeft);
        Assert.Null(ended.DayNumber);
    }
}
