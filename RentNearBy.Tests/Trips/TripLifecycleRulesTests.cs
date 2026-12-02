namespace RentNearBy.Tests.Trips;

public class TripLifecycleRulesTests
{
    private static readonly DateOnly Start = new(2026, 11, 1);
    private static readonly DateOnly End = new(2026, 11, 3);

    private static Trip PlannedTrip(string state = RentNearBy.Core.Models.Outings.OutingStates.Active, DateOnly? start = null, DateOnly? end = null) => new()
    {
        Id = Guid.NewGuid(),
        State = state,
        StartDate = start ?? Start,
        EndDate = end ?? End,
    };

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);


    private static TripEnquiry Stay(string status, int fromDay = 1, int toDay = 2, int? agreed = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Stay,
        Status = status,
        CheckIn = Start.AddDays(fromDay - 1),
        CheckOut = Start.AddDays(toDay),
        AgreedTotal = agreed,
    };

    private static TripEnquiry Taxi(string status, string days = "[1,2,3]", int? fare = null, string? pickup = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Taxi,
        Status = status,
        DaysJson = days,
        CheckIn = Start,
        CheckOut = End.AddDays(1),
        AgreedFare = fare,
        PickupTime = pickup,
    };


    // ---- booking state

    [Fact]
    public void Constants_are_the_wire_values()
    {
        Assert.Equal("draft", TripBookingStates.Draft);
        Assert.Equal("planOnly", TripBookingStates.PlanOnly);
        Assert.Equal("confirming", TripBookingStates.Confirming);
        Assert.Equal("ready", TripBookingStates.Ready);
        Assert.Equal("completed", TripBookingStates.Completed);
    }


    // ---- open for completion / settled

    [Theory]
    [InlineData(TripEnquiryStatuses.Asked, true)]
    [InlineData(TripEnquiryStatuses.Offered, true)]
    [InlineData(TripEnquiryStatuses.Countered, true)]
    [InlineData(TripEnquiryStatuses.FareSent, true)]
    [InlineData(TripEnquiryStatuses.ConfirmedByBoth, false)]
    [InlineData(TripEnquiryStatuses.BookedByTraveller, false)]
    [InlineData(TripEnquiryStatuses.NotAvailable, false)]
    [InlineData(TripEnquiryStatuses.Closed, false)]
    public void IsOpenForCompletion_matrix(string status, bool expected)
        => Assert.Equal(expected, TripBookingStates.IsOpenForCompletion(Stay(status)));

    [Theory]
    [InlineData("Open", true)]
    [InlineData("Collecting", true)]
    [InlineData("Selected", true)]
    [InlineData("Booked", true)]
    [InlineData("InProgress", true)]
    [InlineData("Completed", false)]
    [InlineData("Cancelled", false)]
    [InlineData("Expired", false)]
    public void IsOpenForCompletion_counts_an_active_taxi_request(string state, bool expected)
    {
        var request = new TripTaxiRequestSummary(Guid.NewGuid(), state, "Finding", 1);
        Assert.Equal(expected, TripBookingStates.IsOpenForCompletion(request));
        Assert.Equal(expected, TripBookingStates.AnyOpenForCompletion([Stay(TripEnquiryStatuses.ConfirmedByBoth)], request));
        Assert.True(TripBookingStates.AnyOpenForCompletion([Stay(TripEnquiryStatuses.Asked)], request));
    }

    [Theory]
    [InlineData(TripEnquiryStatuses.ConfirmedByBoth, true)]
    [InlineData(TripEnquiryStatuses.BookedByTraveller, false)]
    [InlineData(TripEnquiryStatuses.Asked, false)]
    [InlineData(TripEnquiryStatuses.NotAvailable, false)]
    public void IsSettled_is_confirmed_by_both_only(string status, bool expected)
        => Assert.Equal(expected, TripBookingStates.IsSettled(Stay(status)));

    // ---- reminder instants

    [Fact]
    public void Reminder_constants_match_the_contract()
    {
        Assert.Equal(24, TripReminderRules.NoReplyHours);
        Assert.Equal(48, TripReminderRules.WindowHours);
        Assert.Equal(3, TripReminderRules.DaysBeforeStart);
        Assert.Equal(9, TripReminderRules.StartsInHourIst);
        Assert.Equal(7, TripReminderRules.TodayHourIst);
        Assert.Equal(10, TripReminderRules.MarkCompleteHourIst);
        Assert.Equal(7, TripReminderRules.AutoCompleteDays);
    }

    [Fact]
    public void Due_instants_are_ist_hours_in_utc()
    {
        var start = new DateOnly(2026, 11, 4);
        Assert.Equal(Utc(2026, 11, 1, 3, 30), TripReminderRules.StartsInDueUtc(start));
        Assert.Equal(Utc(2026, 11, 4, 1, 30), TripReminderRules.TodayDueUtc(start));
        Assert.Equal(Utc(2026, 11, 4, 4, 30), TripReminderRules.MarkCompleteDueUtc(new DateOnly(2026, 11, 3)));
    }

    [Fact]
    public void InWindow_edges()
    {
        var due = Utc(2026, 11, 1, 3, 30);
        Assert.False(TripReminderRules.InWindow(due, due.AddTicks(-1)));
        Assert.True(TripReminderRules.InWindow(due, due));
        Assert.True(TripReminderRules.InWindow(due, due.AddHours(47).AddMinutes(59)));
        Assert.False(TripReminderRules.InWindow(due, due.AddHours(48)));
        Assert.False(TripReminderRules.InWindow(due, due.AddDays(10)));
    }

    [Fact]
    public void Dedupe_keys_are_unique_per_case_and_date()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Assert.Equal($"rem:t:{id:N}:20261104", TripReminderRules.TravellerKey(id, new DateOnly(2026, 11, 4)));
        Assert.Equal($"d3:{id}:20261104", TripReminderRules.StartsInKey(id, new DateOnly(2026, 11, 4)));
        Assert.Equal($"d0:{id}:20261104", TripReminderRules.TodayKey(id, new DateOnly(2026, 11, 4)));
        Assert.Equal($"done:{id}:20261103", TripReminderRules.MarkCompleteKey(id, new DateOnly(2026, 11, 3)));
        Assert.NotEqual(TripReminderRules.StartsInKey(id, new DateOnly(2026, 11, 4)), TripReminderRules.StartsInKey(id, new DateOnly(2026, 11, 5)));
        Assert.True(TripReminderRules.StartsInKey(id, Start).Length <= 80);
    }

    [Fact]
    public void TodayBody_samples()
    {
        Assert.Equal("Pickup 8:30 am. Tap for the driver's number.",
            TripReminderRules.TodayBody([Taxi(TripEnquiryStatuses.BookedByTraveller, pickup: "08:30")], Start));
        Assert.Equal("Tap for your bookings.", TripReminderRules.TodayBody([], Start));
        Assert.Equal("Tap for your bookings.", TripReminderRules.TodayBody([Taxi(TripEnquiryStatuses.BookedByTraveller)], Start));
        Assert.Equal("Tap for your bookings.", TripReminderRules.TodayBody([Taxi(TripEnquiryStatuses.FareSent, pickup: "08:30")], Start));
        Assert.Equal("Tap for your bookings.", TripReminderRules.TodayBody([Stay(TripEnquiryStatuses.ConfirmedByBoth)], Start));
    }

    [Fact]
    public void TodayBody_ignores_later_taxis_and_journey_cars()
    {
        var later = Taxi(TripEnquiryStatuses.BookedByTraveller, days: "[2,3]", pickup: "07:00");
        later.CheckIn = Start.AddDays(1);
        var car = new TripEnquiry
        {
            Id = Guid.NewGuid(),
            TripId = Guid.NewGuid(),
            Kind = TripEnquiryKinds.Taxi,
            Day = 2,
            DaysJson = "[2]",
            CheckIn = Start.AddDays(1),
            CheckOut = Start.AddDays(2),
            Status = TripEnquiryStatuses.BookedByTraveller,
            PickupTime = "06:00",
            ContextJson = $$"""{"city":"Badrinath","journeyId":"{{Guid.NewGuid()}}","legIndex":1}""",
        };
        var local = Taxi(TripEnquiryStatuses.ConfirmedByBoth, days: "[1]", pickup: "09:15");

        Assert.Equal("Tap for your bookings.", TripReminderRules.TodayBody([later, car], Start));
        Assert.Equal("Pickup 9:15 am. Tap for the driver's number.", TripReminderRules.TodayBody([car, later, local], Start));
    }

    // ---- trip window rules

    [Theory]
    [InlineData(2026, 10, 31, false)]
    [InlineData(2026, 11, 1, true)]
    [InlineData(2026, 11, 3, true)]
    [InlineData(2026, 11, 4, false)]
    public void IsRunning_is_inclusive_of_start_and_end(int y, int m, int d, bool expected)
        => Assert.Equal(expected, TripReminderRules.IsRunning(PlannedTrip(), new DateOnly(y, m, d)));

    [Theory]
    [InlineData(2026, 10, 31, false)]
    [InlineData(2026, 11, 1, true)]
    [InlineData(2026, 11, 3, true)]
    [InlineData(2026, 11, 20, true)]
    public void CanComplete_from_the_first_day(int y, int m, int d, bool expected)
        => Assert.Equal(expected, TripReminderRules.CanComplete(PlannedTrip(), new DateOnly(y, m, d)));

    [Fact]
    public void CanComplete_a_trip_with_no_dates_any_day()
    {
        var t = PlannedTrip();
        t.StartDate = null;
        t.EndDate = null;
        Assert.True(TripReminderRules.CanComplete(t, new DateOnly(2020, 1, 1)));
        t.StartDate = Start;
        Assert.True(TripReminderRules.CanComplete(t, new DateOnly(2026, 12, 1)));
    }

    [Theory]
    [InlineData(2026, 10, 29, 3)]
    [InlineData(2026, 10, 31, 1)]
    [InlineData(2026, 11, 1, 0)]
    [InlineData(2026, 11, 3, -2)]
    public void DaysLeft_is_the_real_gap(int y, int m, int d, int expected)
        => Assert.Equal(expected, TripReminderRules.DaysLeft(Start, new DateOnly(y, m, d)));

    [Theory]
    [InlineData(2026, 10, 31, false)]
    [InlineData(2026, 11, 1, true)]
    [InlineData(2026, 11, 3, true)]
    [InlineData(2026, 11, 4, true)]
    [InlineData(2026, 11, 5, false)]
    public void ProblemAllowed_runs_to_end_plus_one(int y, int m, int d, bool expected)
        => Assert.Equal(expected, TripReminderRules.ProblemAllowed(PlannedTrip(), new DateOnly(y, m, d)));

    [Theory]
    [InlineData(2026, 11, 9, false)]
    [InlineData(2026, 11, 10, true)]
    [InlineData(2026, 12, 1, true)]
    public void AutoCompleteDue_seven_days_after_the_end(int y, int m, int d, bool expected)
        => Assert.Equal(expected, TripReminderRules.AutoCompleteDue(End, new DateOnly(y, m, d)));

    // ---- problem kinds

    [Fact]
    public void Problem_kinds_map_to_fail_reasons_and_expected_kinds()
    {
        Assert.Equal(4, TripProblemKinds.All.Length);
        Assert.Equal(TripFailReasons.ProblemDriverNoShow, TripProblemKinds.FailReasonOf(TripProblemKinds.DriverNoShow));
        Assert.Equal(TripFailReasons.ProblemHostNoRoom, TripProblemKinds.FailReasonOf(TripProblemKinds.HostNoRoom));
        Assert.Null(TripProblemKinds.FailReasonOf(TripProblemKinds.RoadClosed));
        Assert.Null(TripProblemKinds.FailReasonOf(TripProblemKinds.Other));
        Assert.True(TripProblemKinds.MarksBooking(TripProblemKinds.DriverNoShow));
        Assert.True(TripProblemKinds.MarksBooking(TripProblemKinds.HostNoRoom));
        Assert.False(TripProblemKinds.MarksBooking(TripProblemKinds.RoadClosed));
        Assert.False(TripProblemKinds.MarksBooking(TripProblemKinds.Other));
        Assert.Equal(TripEnquiryKinds.Taxi, TripProblemKinds.ExpectedKind(TripProblemKinds.DriverNoShow));
        Assert.Equal(TripEnquiryKinds.Stay, TripProblemKinds.ExpectedKind(TripProblemKinds.HostNoRoom));
    }

    // ---- travel between cities (CONTRACT_MCB D6): Haridwar days 1-2, Badrinath days 3-4, day 3 = travel day

    private static readonly Guid JourneyA = Guid.Parse("dddddddd-0000-0000-0000-00000000000a");
    private static readonly Guid JourneyB = Guid.Parse("dddddddd-0000-0000-0000-00000000000b");


    private static TripEnquiry Segment(string status, int car, Guid? journey = null, int? fare = null) => new()
    {
        Id = Guid.NewGuid(),
        TripId = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Taxi,
        Status = status,
        Day = 3,
        DaysJson = "[3]",
        CheckIn = Start.AddDays(2),
        CheckOut = Start.AddDays(3),
        AgreedFare = fare,
        ContextJson = $$"""{"city":"Badrinath","journeyId":"{{journey ?? JourneyA}}","legIndex":{{car}}}""",
    };

    private static Trip FourDayTrip() => PlannedTrip(end: Start.AddDays(3));

    // A saved journey whose cars were all asked (answer Free), travelling on the given date (default: day 3).
    private static SavedJourney Saved(Guid id, int cars = 2, DateOnly? date = null)
    {
        var journey = new SavedJourney { Id = id, TravelDate = date ?? Start.AddDays(2), Cars = (short)cars };
        for (var car = 1; car <= cars; car++)
            journey.Legs.Add(new SavedJourneyLeg
            {
                LegIndex = (short)car, LastEnquiryId = Guid.NewGuid(), LastKnownStatus = JourneyLegStatuses.Free, DriverAvailable = true,
            });
        return journey;
    }

    private static SavedJourney SavedA(int cars = 2) => Saved(JourneyA, cars);

    [Fact]
    public void Morning_reminder_keys_are_short_and_keyed_by_person_and_date()
    {
        var user = Guid.NewGuid();
        var key = TripReminderRules.TravellerKey(user, new DateOnly(2026, 11, 3));
        Assert.StartsWith("rem:t:", key);
        Assert.EndsWith(":20261103", key);
        Assert.Contains(user.ToString("N"), key);
        Assert.True(key.Length <= 80);
        Assert.NotEqual(TripReminderRules.HostKey(user, new DateOnly(2026, 11, 3)), key);
    }

    // ---- travel-eve reminder and route titles (CONTRACT_MCD D3, D4)

    [Fact]
    public void TravelEveDueUtc_is_18_ist_of_the_eve()
    {
        Assert.Equal(18, TripReminderRules.TravelEveHourIst);
        Assert.Equal(Utc(2026, 11, 2, 12, 30), TripReminderRules.TravelEveDueUtc(new DateOnly(2026, 11, 3)));
    }

    [Fact]
    public void TravelEveInWindow_is_the_eve_only()
    {
        var travel = new DateOnly(2026, 11, 3);
        Assert.True(TripReminderRules.TravelEveInWindow(travel, Utc(2026, 11, 2, 12, 30)));
        Assert.False(TripReminderRules.TravelEveInWindow(travel, Utc(2026, 11, 2, 12, 29)));
        Assert.True(TripReminderRules.TravelEveInWindow(travel, Utc(2026, 11, 2, 18, 29)));
        Assert.False(TripReminderRules.TravelEveInWindow(travel, Utc(2026, 11, 2, 18, 30)));
        Assert.False(TripReminderRules.TravelEveInWindow(travel, Utc(2026, 11, 4, 12, 30)));
    }

    [Fact]
    public void TravelEveKey_format_and_length()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var key = TripReminderRules.TravelEveKey(id, new DateOnly(2026, 11, 3));
        Assert.Equal($"trv:{id}:20261103", key);
        Assert.True(key.Length <= 80);
        Assert.NotEqual(key, TripReminderRules.TravelEveKey(id, new DateOnly(2026, 11, 4)));
        Assert.NotEqual(TripReminderRules.StartsInKey(id, new DateOnly(2026, 11, 3)), key);
    }

    [Fact]
    public void RouteTitle_one_city_two_cities_and_cut()
    {
        Assert.Equal("Haridwar", TripReminderRules.RouteTitle(["Haridwar"]));
        Assert.Equal("Haridwar → Badrinath", TripReminderRules.RouteTitle(["Haridwar", "Badrinath"]));
        var cut = TripReminderRules.RouteTitle(["Haridwar", "Rishikesh", "Joshimath", "Badrinath"]);
        Assert.True(cut.Length <= 40);
        Assert.EndsWith("…", cut);
        Assert.StartsWith("Haridwar → Rishikesh", cut);
    }

    // ---- step journeys in the booking map (keyed by role, leg, car)

    private static readonly Guid StepJourney = Guid.Parse("dddddddd-0000-0000-0000-0000000000c1");

    private static TripEnquiry StepRow(string status, int car, string role, DateOnly date) => new()
    {
        Id = Guid.NewGuid(),
        TripId = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Taxi,
        Status = status,
        Day = TripExecutionRules.DayOf(Start, date),
        DaysJson = $"[{TripExecutionRules.DayOf(Start, date)}]",
        CheckIn = date,
        CheckOut = date.AddDays(1),
        ContextJson = $$"""{"city":"Nainital","journeyId":"{{StepJourney}}","legIndex":{{car}},"role":"{{role}}"}""",
    };


    // ---- My Trips active / past (IST day)

    private static readonly DateOnly Today = new(2026, 11, 10);

    // ---- reminders and summaries on the Make it easy rows











}
