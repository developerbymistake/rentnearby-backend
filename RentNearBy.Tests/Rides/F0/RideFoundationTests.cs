using System.Text.Json;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Rides.F0;

public class RideFoundationTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Kind_constants_and_wire_round_trip()
    {
        Assert.Equal("R", OutingKinds.Ride);
        Assert.Equal("ride", OutingKinds.WireRide);
        Assert.Equal(new[] { "P", "E", "R" }, OutingKinds.All.ToArray());
        Assert.Equal("'P', 'E', 'R'", OutingKinds.SqlList);
        foreach (var code in OutingKinds.All)
            Assert.Equal(code, OutingKinds.FromWire(OutingKinds.ToWire(code)));
        Assert.Equal("ride", OutingKinds.ToWire(OutingKinds.Ride));
        Assert.Equal("event", OutingKinds.ToWire(OutingKinds.Event));
        Assert.Equal("plan", OutingKinds.ToWire(OutingKinds.Plan));
        Assert.Null(OutingKinds.FromWire("rideout"));
        Assert.True(OutingFields.IsValidKind("ride"));
    }

    [Fact]
    public void Timed_and_destination_helpers()
    {
        Assert.True(OutingKinds.IsTimed(OutingKinds.Event));
        Assert.True(OutingKinds.IsTimed(OutingKinds.Ride));
        Assert.False(OutingKinds.IsTimed(OutingKinds.Plan));
        Assert.True(OutingKinds.HasDestination(OutingKinds.Plan));
        Assert.True(OutingKinds.HasDestination(OutingKinds.Ride));
        Assert.False(OutingKinds.HasDestination(OutingKinds.Event));
    }

    [Fact]
    public void A_ride_is_live_from_its_ist_day_until_it_completes()
    {
        var day = new DateOnly(2026, 12, 12);
        string Of(DateOnly today, string state = OutingStates.Active)
            => OutingWireStatuses.Of(state, OutingKinds.Ride, null, day, day, today);
        Assert.Equal(OutingWireStatuses.Upcoming, Of(day.AddDays(-1)));
        Assert.Equal(OutingWireStatuses.Live, Of(day));
        // Still Active the day after = held by a booked stay night (or the sweep lag): live, never upcoming again.
        Assert.Equal(OutingWireStatuses.Live, Of(day.AddDays(1)));
        Assert.Equal(OutingWireStatuses.Completed, Of(day, OutingStates.Completed));
        // An event never reads live, unchanged.
        Assert.Equal(OutingWireStatuses.Upcoming, OutingWireStatuses.Of(OutingStates.Active, OutingKinds.Event, null, day, day, day));
    }

    [Fact]
    public void Seed_pin_of_the_ride_key()
    {
        Assert.Equal("SeekerRides", SeekerPlanKeys.Rides);
        Assert.Contains(SeekerPlanKeys.Rides, SeekerPlanKeys.All);
        Assert.Equal(3, SeekerPlanKeys.FreeDefault(SeekerPlanKeys.Rides));
        Assert.Equal(6, SeekerPlanKeys.PlusDefault(SeekerPlanKeys.Rides));
        Assert.Equal("Active rides", SeekerPlanValueRules.Label(SeekerPlanKeys.Rides));
        Assert.Equal((0, SeekerPlanValueRules.CountMax), SeekerPlanValueRules.Range(SeekerPlanKeys.Rides));
        Assert.Null(SeekerPlanValueRules.KeyError(SeekerPlanKeys.Rides, 0));
    }

    [Fact]
    public void Ride_error_types()
    {
        Assert.Equal(409, SocialErrorTypes.StatusOf(SocialErrorTypes.RideLimitReached));
        Assert.Equal("You have reached your rides limit.", SocialErrorTypes.MessageOf(SocialErrorTypes.RideLimitReached));
        Assert.Equal(409, SocialErrorTypes.StatusOf(SocialErrorTypes.TaxiNotForRides));
        Assert.Equal("Taxi is not available for a bike ride.", SocialErrorTypes.MessageOf(SocialErrorTypes.TaxiNotForRides));
        Assert.Equal(409, SocialErrorTypes.Contract[SocialErrorTypes.RideLimitReached]);
        Assert.Equal(409, SocialErrorTypes.Contract[SocialErrorTypes.TaxiNotForRides]);
        Assert.True(SocialErrorTypes.IsCap(SocialErrorTypes.RideLimitReached));
        Assert.False(SocialErrorTypes.IsCap(SocialErrorTypes.TaxiNotForRides));
    }

    [Fact]
    public void Report_types_and_contexts_know_a_ride()
    {
        Assert.Equal("Ride", SocialReportTypes.Ride);
        Assert.Contains(SocialReportTypes.Ride, SocialReportTypes.All);
        Assert.Equal(SocialReportTypes.Ride, SocialReportTypes.OfKind(OutingKinds.Ride));
        Assert.Equal(SocialReportTypes.Event, SocialReportTypes.OfKind(OutingKinds.Event));
        Assert.Equal(SocialReportTypes.Plan, SocialReportTypes.OfKind(OutingKinds.Plan));
        Assert.True(SocialReportTypes.IsOuting(SocialReportTypes.Ride));
        Assert.False(SocialReportTypes.IsOuting(SocialReportTypes.Message));
        Assert.Equal("'Plan', 'Event', 'Ride'", SocialReportTypes.OutingSqlList);
        Assert.Contains(UserReportContexts.Ride, UserReportContexts.All);
    }

    [Fact]
    public void Limits_and_counts_answer_per_kind()
    {
        var limits = SocialTestSeams.SeekerLimitsOf(4);
        Assert.Equal(1, limits.Limit(OutingKinds.Ride));
        Assert.Equal(1, limits.FreeLimit(OutingKinds.Ride));
        Assert.Equal(6, limits.PaidLimit(OutingKinds.Ride));
        Assert.Equal(2, limits.Limit(OutingKinds.Event));
        Assert.Equal(4, limits.Limit(OutingKinds.Plan));

        var counts = new OwnerCounts(1, 2, 3, 4, false, 0, OpenRides: 5, LockedRides: 6);
        Assert.Equal(5, counts.Open(OutingKinds.Ride));
        Assert.Equal(6, counts.Locked(OutingKinds.Ride));
        Assert.Equal(3, counts.Open(OutingKinds.Event));
        Assert.Equal(1, counts.Open(OutingKinds.Plan));
        Assert.Equal(0, OwnerCounts.Zero.Open(OutingKinds.Ride));
    }

    private static OutingLockRow Row(string kind, int minute, bool women = false, bool locked = false)
        => new(Guid.NewGuid(), kind, T0.AddMinutes(minute), women, locked);

    [Fact]
    public void Lock_choice_keeps_the_newest_ride_open_on_free()
    {
        var rides = Enumerable.Range(1, 3).Select(i => Row(OutingKinds.Ride, i)).ToList();
        var plans = Enumerable.Range(1, 2).Select(i => Row(OutingKinds.Plan, i)).ToList();
        var open = rides.Concat(plans).ToList();
        var t = OutingLockChoice.Choose(open, [], planLimit: 4, eventLimit: 2, genderOnlyAllowed: false, entitledNow: false, rideLimit: 1);
        Assert.Equal(2, t.Lock.Count);
        Assert.DoesNotContain(rides[2].Id, t.Lock);
        Assert.Contains(rides[0].Id, t.Lock);
        Assert.Contains(rides[1].Id, t.Lock);
        Assert.Equal((0, 0, 2), (t.LockedPlans, t.LockedEvents, t.LockedRides));
    }

    [Fact]
    public void Lock_choice_unlocks_rides_up_to_the_paid_limit_when_entitled()
    {
        var locked = Enumerable.Range(1, 8).Select(i => Row(OutingKinds.Ride, i, locked: true)).ToList();
        var t = OutingLockChoice.Choose([], locked, 10, 6, true, entitledNow: true, rideLimit: 6);
        Assert.Equal(6, t.Unlock.Count);
        Assert.Equal(2, t.LockedRides);
        Assert.Empty(t.Lock);
    }

    [Fact]
    public void Lock_choice_locks_a_women_only_ride_without_the_key()
    {
        var w = Row(OutingKinds.Ride, 1, women: true);
        var t = OutingLockChoice.Choose([w], [], 4, 2, genderOnlyAllowed: false, entitledNow: false, rideLimit: 1);
        Assert.Equal(new[] { w.Id }, t.Lock.ToArray());
        Assert.Equal(1, t.LockedRides);
    }

    [Fact]
    public void Drift_counts_rides()
    {
        var free = SocialTestSeams.SeekerLimitsOf(4);
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 1), free));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 2), free));
        var plus = SocialTestSeams.SeekerLimitsOf(10, plus: true);
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 6), plus));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 7), plus));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 2, LockedRides: 1), plus));
    }

    [Fact]
    public void Locked_items_facts_carry_free_rides()
    {
        var facts = OutingLockRules.Facts(SocialTestSeams.SeekerLimitsOf(4));
        Assert.Equal(1, facts.FreeRides);
        Assert.Equal(OutingLockReasons.Plan, facts.LockReason);
        var data = JsonSerializer.Serialize(OutingLockRules.LockedData(OutingKinds.Ride, SocialTestSeams.SeekerLimitsOf(4)));
        Assert.Contains("\"kind\":\"ride\"", data);
    }

    [Theory]
    [InlineData(0, 0, 1, "Plus ended. 1 ride is locked. Subscribe again to unlock it, or delete some.")]
    [InlineData(0, 0, 2, "Plus ended. 2 rides are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(1, 0, 1, "Plus ended. 1 plan and 1 ride are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(2, 1, 3, "Plus ended. 2 plans, 1 event and 3 rides are locked. Subscribe again to unlock them, or delete some.")]
    [InlineData(0, 0, 0, "Bakhli Plus has ended. You are on the free plan now.")]
    public void End_notice_names_rides(int plans, int events, int rides, string expected)
        => Assert.Equal(expected, SeekerPlanCopy.Ended(plans, events, rides));

    [Fact]
    public void Meet_point_rules()
    {
        Assert.True(OutingFields.IsValidMeetPoint(29.38, 79.46));
        Assert.True(OutingFields.IsValidMeetPoint(8.08, 77.55));
        Assert.False(OutingFields.IsValidMeetPoint(null, 79.46));
        Assert.False(OutingFields.IsValidMeetPoint(29.38, null));
        Assert.False(OutingFields.IsValidMeetPoint(51.5, -0.12));
        Assert.False(OutingFields.IsValidMeetPoint(5.9, 79.0));
        Assert.False(OutingFields.IsValidMeetPoint(29.0, 97.6));
        Assert.False(OutingFields.IsValidMeetPoint(double.NaN, 79.0));

        Assert.True(OutingFields.MeetName("Tallital Boat Club, Nainital").Ok);
        Assert.Equal(OutingFields.FieldMeet, OutingFields.MeetName("A").Error!.Field);
        Assert.Equal(SocialErrorTypes.InvalidPlan, OutingFields.MeetName("A").Error!.ErrorType);
        Assert.Equal(SocialErrorTypes.TextNotAllowed, OutingFields.MeetName("Call 9876543210").Error!.ErrorType);
        Assert.Equal(SocialErrorTypes.TextTooLong, OutingFields.MeetName(new string('a', 121)).Error!.ErrorType);

        Assert.Equal("In front of the boat club gate", OutingFields.MeetLandmark("  In front of the boat club gate ").Value);
        Assert.Equal(OutingFields.FieldMeetLandmark, OutingFields.MeetLandmark("ab").Error!.Field);
        Assert.Equal(SocialErrorTypes.InvalidPlan, OutingFields.MeetLandmark("").Error!.ErrorType);
        Assert.Equal(SocialErrorTypes.TextNotAllowed, OutingFields.MeetLandmark("9876543210").Error!.ErrorType);

        Assert.Equal("Nainital district", OutingFields.MeetDetail(" Nainital district "));
        Assert.Null(OutingFields.MeetDetail(null));
        Assert.Null(OutingFields.MeetDetail(new string('a', 121)));
    }

    [Fact]
    public void Ride_limits_are_pinned()
    {
        Assert.Equal(2, OutingLimits.MeetNameMin);
        Assert.Equal(120, OutingLimits.MeetNameMax);
        Assert.Equal(120, OutingLimits.MeetDetailMax);
        Assert.Equal(3, OutingLimits.MeetLandmarkMin);
        Assert.Equal(120, OutingLimits.MeetLandmarkMax);
        Assert.Equal(1, OutingLimits.RideStayNights);
        Assert.Equal(OutingLimits.LatestEventsMax, OutingLimits.RideSquadsMax);
        Assert.Equal(2 * OutingLimits.RideSquadsMax, OutingLimits.RideSquadsFirstRead);
    }

    [Fact]
    public void Create_body_reads_the_meet_object_and_refuses_unknown_members()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        const string body = """
            {"clientTripId":"8a0f2f1e-2b7c-4a55-9d33-0f3f1e2b7c4a","kind":"ride","title":"Sunrise ride","seats":11,"joinGender":"A",
             "visibility":"public","cityKey":123,"eventAt":"2026-12-12T06:00:00+05:30",
             "meet":{"name":"Tallital Boat Club","detail":"Nainital district","landmark":"Boat club gate","latitude":29.38,"longitude":79.46}}
            """;
        var r = JsonSerializer.Deserialize<CreateTripRequest>(body, web)!;
        Assert.Equal("ride", r.Kind);
        Assert.Equal("Tallital Boat Club", r.Meet!.Name);
        Assert.Equal("Boat club gate", r.Meet.Landmark);
        Assert.Equal(29.38, r.Meet.Latitude);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CreateTripRequest>(
            """{"kind":"ride","meet":{"name":"x","pin":true}}""", web));
    }

    [Fact]
    public void Card_and_page_carry_the_meet_fields_only_when_set()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var plan = JsonSerializer.Serialize(new OutingPageDto { Kind = "plan" }, web);
        Assert.DoesNotContain("meetName", plan);
        Assert.DoesNotContain("\"meet\"", plan);
        var ride = JsonSerializer.Serialize(new OutingPageDto
        {
            Kind = "ride", MeetName = "Boat Club",
            Meet = new OutingMeetDto { Name = "Boat Club", Landmark = "Gate", Latitude = 29.38, Longitude = 79.46 },
        }, web);
        Assert.Contains("\"meetName\":\"Boat Club\"", ride);
        Assert.Contains("\"meet\":{\"name\":\"Boat Club\",\"landmark\":\"Gate\",\"latitude\":29.38,\"longitude\":79.46}", ride);
        Assert.Contains("\"freeRides\":0", JsonSerializer.Serialize(new LockedItemsDto(), web));
        Assert.Contains("\"rideSquads\":[]", JsonSerializer.Serialize(new ExploreHomeDto(), web));
    }

    [Fact]
    public void Plan_state_that_keeps_paid_numbers_does_not_drift_on_rides()
    {
        var held = SocialTestSeams.SeekerLimitsOf(4) with { PlanState = OwnerPlanCardStates.OnHold };
        Assert.False(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 6), held));
        Assert.True(OutingLockRules.Drifted(new OwnerCounts(0, 0, 0, 0, false, 0, OpenRides: 7), held));
    }
}
