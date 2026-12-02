using RentNearBy.Api.Handlers;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Trips;

// Journey integrity, owner C: shared guards, send results, replay and step rules (pure parts; the DB paths skip without PostgreSQL).
public class TripGuardsTests
{
    private static readonly DateTime Now = new(2026, 11, 12, 6, 0, 0, DateTimeKind.Utc);

    private static TripEnquiry Row(Guid trip, string kind, string? step, string status = TripEnquiryStatuses.Asked, double ageHours = 1)
        => new() { Id = Guid.NewGuid(), TripId = trip, Kind = kind, StepKey = step, Status = status, ListingId = Guid.NewGuid(), CreatedAt = Now.AddHours(-ageHours) };

    // ----- results -----

    [Fact]
    public void Send_status_for_partial_cover_and_booked_driver_is_truthful()
    {
        Assert.Equal("OpenForOtherNights", TripSendStatuses.FromSkip(TripSkipReasons.OpenForOtherNights));
        Assert.Equal("AlreadyBooked", TripSendStatuses.FromSkip(TripSkipReasons.AlreadyBooked));
        Assert.Equal("AlreadyOpen", TripSendStatuses.FromSkip(TripSkipReasons.AlreadyOpen));
    }

    [Fact]
    public void Results_never_say_Sent_for_a_skipped_host()
    {
        var id = Guid.NewGuid();
        var results = TripBulk.BuildResults([id], new HashSet<Guid>(), new List<Guid>(),
            [(id, TripSkipReasons.OpenForOtherNights)], [], null);
        Assert.Equal("OpenForOtherNights", results.Single().Status);
        Assert.NotEqual("Sent", results.Single().Status);
    }

    // ----- replay (B6b) -----

    [Fact]
    public void Replay_of_an_open_row_of_the_same_trip_step_and_kind_counts()
    {
        var trip = Guid.NewGuid();
        var row = Row(trip, TripEnquiryKinds.Stay, "stay:1");
        var (replay, stale) = TripGuards.SplitReplay([row], trip, TripEnquiryKinds.Stay, "stay:1", Now);
        Assert.Single(replay);
        Assert.Empty(stale);
    }

    [Theory]
    [InlineData("otherTrip")]
    [InlineData("otherStep")]
    [InlineData("otherKind")]
    [InlineData("withdrawn")]
    [InlineData("old")]
    public void Replay_of_any_other_row_is_never_replayed(string why)
    {
        var trip = Guid.NewGuid();
        var row = why switch
        {
            "otherTrip" => Row(Guid.NewGuid(), TripEnquiryKinds.Stay, "stay:1"),
            "otherStep" => Row(trip, TripEnquiryKinds.Stay, "stay:2"),
            "otherKind" => Row(trip, TripEnquiryKinds.Taxi, "stay:1"),
            "withdrawn" => Row(trip, TripEnquiryKinds.Stay, "stay:1", TripEnquiryStatuses.Closed),
            _ => Row(trip, TripEnquiryKinds.Stay, "stay:1", ageHours: 25),
        };
        var (replay, stale) = TripGuards.SplitReplay([row], trip, TripEnquiryKinds.Stay, "stay:1", Now);
        Assert.Empty(replay);
        Assert.Contains(row.ListingId, stale);
    }

    // ----- step key vs kind vs day (M2) -----

    // One city per plan: the stay step is the constant "stay"; per-city and planner steps are gone.
    [Fact]
    public void Only_the_stay_step_fits_a_stay()
    {
        Assert.Null(TripGuards.StepMismatch("stay", TripShortlistKinds.Stay));
        Assert.NotNull(TripGuards.StepMismatch("stay:1", TripShortlistKinds.Stay));
        Assert.NotNull(TripGuards.StepMismatch(null, TripShortlistKinds.Stay));
        Assert.NotNull(TripGuards.StepMismatch("stay", TripShortlistKinds.Taxi));
        Assert.NotNull(TripGuards.StepMismatch("taxi", TripShortlistKinds.Taxi));
    }

    [Fact]
    public void Shortlist_gaps_skip_server_closed_hosts_and_refuse_unknown_ones()
    {
        var closedByClock = Guid.NewGuid();
        var neverShortlisted = Guid.NewGuid();
        var serverClosed = new HashSet<Guid> { closedByClock };

        var none = TripGuards.ShortlistGaps([], serverClosed);
        Assert.False(none.Refuse);
        Assert.Empty(none.Skip);
        var (refuse, skip) = TripGuards.ShortlistGaps([closedByClock], serverClosed);
        Assert.False(refuse);
        Assert.Equal([closedByClock], skip);
        Assert.True(TripGuards.ShortlistGaps([closedByClock, neverShortlisted], serverClosed).Refuse);
        Assert.Equal(
            [TripShortlistClosedReasons.NoReply, TripShortlistClosedReasons.Unavailable], TripGuards.ServerCloseReasons);
    }

    // ----- cap, nights, completed, listing -----

    [Theory]
    [InlineData(0, 3, true)]
    [InlineData(2, 1, true)]
    [InlineData(3, 1, false)]
    [InlineData(2, 2, false)]
    public void Step_cap_counts_open_rows_and_new_rows(int open, int added, bool fits)
        => Assert.Equal(fits, TripGuards.StepHasRoomFor(open, added));

    [Fact]
    public void Open_row_for_fewer_nights_does_not_cover_the_request()
    {
        var row = new TripEnquiry { CheckIn = new DateOnly(2026, 12, 1), CheckOut = new DateOnly(2026, 12, 3) };
        Assert.True(TripGuards.CoversNights(row, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3)));
        Assert.True(TripGuards.CoversNights(row, new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 3)));
        Assert.False(TripGuards.CoversNights(row, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 4)));
    }

    [Fact]
    public void Completed_trip_is_refused_and_a_live_trip_is_not()
    {
        Assert.NotNull(TripGuards.TripNotCompleted(new Trip { State = OutingStates.Completed }));
        Assert.NotNull(TripGuards.TripNotCompleted(new Trip { State = OutingStates.Deleted }));
        Assert.Null(TripGuards.TripNotCompleted(new Trip { State = OutingStates.Active }));
    }

    [Theory]
    [InlineData(false, StayStatuses.Approved, true)]
    [InlineData(true, StayStatuses.Approved, false)]
    [InlineData(false, StayStatuses.Rejected, false)]
    public void Listing_is_live_only_when_approved_and_not_deleted(bool deleted, string status, bool live)
        => Assert.Equal(live, TripGuards.ListingLive(deleted, status, StayStatuses.Approved));
}
