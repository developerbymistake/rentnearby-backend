using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.Trips;

// Issue 16 v7 (trip parts, Complete my plan), Decision 14 stay half and issue 10 (one open enquiry per trip and stay).
public class TripPartsTests
{
    private static readonly DateOnly Start = new(2026, 12, 1);



    private static TripEnquiry Stay(string status, int night = 1, Guid? listing = null) => new()
    {
        Id = Guid.NewGuid(), TripId = Guid.NewGuid(), Kind = TripEnquiryKinds.Stay, Status = status, ListingId = listing ?? Guid.NewGuid(),
        Day = (short)night, CheckIn = Start.AddDays(night - 1), CheckOut = Start.AddDays(night),
        ContextJson = "{\"city\":\"Nainital\"}", UpdatedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
    };

    private static TripTaxiRequestSummary Request(string state) => new(Guid.NewGuid(), state, "view", 1);












    [Fact]
    public void Booked_stay_locks_the_plan_in_the_dto_and_the_taxi_lock_wins()
    {
        var booked = Stay(TripEnquiryStatuses.ConfirmedByBoth, 2);
        var earlier = Stay(TripEnquiryStatuses.BookedByTraveller, 1);
        var today = Start.AddDays(-10);
        var dto = TripTaxiRequestFields.PlanLock(null, [Stay(TripEnquiryStatuses.Asked), booked, earlier], today);
        Assert.Equal((true, PlanLockReasons.StayBookingActive, earlier.Id), (dto.Locked, dto.Reason, dto.EnquiryId));
        Assert.Null(dto.RequestId);
        Assert.False(TripTaxiRequestFields.PlanLock(null, [Stay(TripEnquiryStatuses.Asked)], today).Locked);
        Assert.Equal(PlanLockReasons.TaxiRequestActive, TripTaxiRequestFields.PlanLock(Request(RequestStates.Open), [booked], today).Reason);
    }

    // Audit BREAK: a booked stay whose check-out has come can no longer be cancelled ("This stay has already ended."), so it
    // must not lock the plan or refuse a delete for ever. The lock follows the cancel rule (ended once CheckOut <= today IST).
    [Fact]
    public void Ended_booked_stay_does_not_lock_the_plan()
    {
        var night1 = Stay(TripEnquiryStatuses.ConfirmedByBoth, 1);   // CheckOut = Start + 1
        var night2 = Stay(TripEnquiryStatuses.BookedByTraveller, 2); // CheckOut = Start + 2

        Assert.Equal(night1.Id, TripTaxiRequestFields.PlanLock(null, [night1, night2], Start).EnquiryId);
        Assert.Equal(night2.Id, TripTaxiRequestFields.PlanLock(null, [night1, night2], Start.AddDays(1)).EnquiryId);
        Assert.False(TripTaxiRequestFields.PlanLock(null, [night1, night2], Start.AddDays(2)).Locked);
        Assert.False(TripTaxiRequestFields.PlanLock(null, [night1, night2], Start.AddDays(30)).Locked);

        var noCheckOut = Stay(TripEnquiryStatuses.ConfirmedByBoth, 1);
        noCheckOut.CheckOut = null;
        Assert.True(TripTaxiRequestFields.PlanLock(null, [noCheckOut], Start.AddDays(30)).Locked);
    }

    [Fact]
    public void Stay_lock_ends_on_the_same_day_the_cancel_rule_calls_the_stay_ended()
    {
        var e = Stay(TripEnquiryStatuses.ConfirmedByBoth, 1);
        var checkOut = e.CheckOut!.Value;
        Assert.True(TripTaxiRequestFields.StayLockHolds(e, checkOut.AddDays(-1)));
        Assert.False(TripTaxiRequestFields.StayLockHolds(e, checkOut));
        Assert.False(TripTaxiRequestFields.StayLockHolds(Stay(TripEnquiryStatuses.Asked, 1), Start.AddDays(-5)));
        var taxi = Stay(TripEnquiryStatuses.ConfirmedByBoth, 1);
        taxi.Kind = TripEnquiryKinds.Taxi;
        Assert.False(TripTaxiRequestFields.StayLockHolds(taxi, Start.AddDays(-5)));
        // The cancel handler's ended test, word for word: CheckOut <= today.
        var cancelSource = File.ReadAllText(Path.Combine(BackendRoot(), "RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs"));
        Assert.Contains("if (e.CheckOut is { } checkOut && checkOut <= TripExecutionRules.TodayIst(now))", cancelSource);
    }

    private static string BackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.Api", "RentNearBy.Api.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Backend root not found");
    }

    [Fact]
    public void Stay_lock_refuses_dates_and_names_the_stay()
    {
        var stored = new PlanLockFacts(210000001, new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 20), "X", 2, 0, null, null);
        var enquiryId = Guid.NewGuid();
        Assert.Null(TripPlanLock.UpdateRefusal(PlanLockReasons.StayBookingActive, null, stored, stored with { }, enquiryId));
        var refusal = TripPlanLock.UpdateRefusal(PlanLockReasons.StayBookingActive, null, stored, stored with { End = new DateOnly(2026, 12, 21) }, enquiryId)!;
        Assert.Equal("Plan is locked while your stay booking is active. Cancel the stay booking to edit.", refusal.Message);
        Assert.Equal((PlanLockReasons.StayBookingActive, (Guid?)null, (Guid?)enquiryId), (refusal.Data!.Reason, refusal.Data.RequestId, refusal.Data.EnquiryId));
        Assert.Equal("Cancel your stay booking first.", TripPlanLock.DeleteRefusal(PlanLockReasons.StayBookingActive, null, enquiryId)!.Message);
        Assert.Equal("Cancel the taxi request first.", TripPlanLock.DeleteRefusal(PlanLockReasons.TaxiBookingActive, Guid.NewGuid())!.Message);
    }

    [Fact]
    public void Booked_stay_sql_uses_the_booked_statuses()
    {
        var sql = RentNearBy.Infrastructure.Services.TaxiRequests.TripPlanLockReader.BookedStaySql;
        Assert.Contains("'ConfirmedByBoth', 'BookedByTraveller'", sql);
        Assert.Contains("\"Kind\" = 'Stay'", sql);
        Assert.Contains("AND (\"CheckOut\" IS NULL OR \"CheckOut\" > @today)", sql);
    }

    private static TripEnquiryHandlers.StaySnapshot Snapshot(Guid id)
        => new(id, Guid.NewGuid(), "Deodar", "Approved", true, false, null, null, null, "Nainital", "Nainital", null);



}
