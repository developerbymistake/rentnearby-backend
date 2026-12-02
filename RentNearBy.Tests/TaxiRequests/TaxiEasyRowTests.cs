using System.Text.Json;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Repositories;

namespace RentNearBy.Tests.TaxiRequests;

// Contract section 4: the `taxi` Make it easy row and the trip detail planLock / taxiRequest fields from the new tables.
public class TaxiEasyRowTests
{
    private static readonly DateOnly Start = new(2026, 12, 18);
    private static readonly Guid RequestId = Guid.Parse("3f9a6c2d-1b7e-4f0a-8c55-2e7d9b4a6101");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);



    private static TripTaxiRequestSummary Request(string state, string? view = null, TripTaxiBookingSummary? booking = null, long version = 6)
        => new(RequestId, state, view ?? TaxiRequestViewRules.Derive(state, state == RequestStates.Expired ? RequestEndReasons.NotBooked : null,
            false, state == RequestStates.Open, null, false), version, booking);

    private static TripTaxiBookingSummary Booking(string status) => new(
        Guid.Parse("9b1d4e2a-7c3f-4a6b-8d5e-1f2a3b4c5d61"), status, Start, Start.AddDays(2), "Pradeep Bisht", "Innova Crysta", 7, "Nainital");

    private static TripEnquiry LegacyTaxi(string status) => new()
    {
        Id = Guid.NewGuid(),
        Kind = TripEnquiryKinds.Taxi,
        Status = status,
        ListingName = "Ramesh Taxi",
        DaysJson = "[1,2,3]",
        CheckIn = Start,
        CheckOut = Start.AddDays(3),
        UpdatedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
    };




    [Fact]
    public void Every_request_state_has_a_case()
    {
        var covered = new[]
        {
            RequestStates.Open, RequestStates.Collecting, RequestStates.Selected, RequestStates.Booked, RequestStates.InProgress,
            RequestStates.Completed, RequestStates.Cancelled, RequestStates.Expired,
        };
        Assert.Equal(RequestStates.All.OrderBy(s => s), covered.OrderBy(s => s));
    }










    [Fact]
    public void Summary_rows_count_only_for_the_trip_owner()
    {
        var trip = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var rows = new[]
        {
            new TripTaxiRequestReads.SummaryRow { RequestId = RequestId, TripId = trip, TravellerUserId = Guid.NewGuid(), Status = RequestStates.Open },
        };
        Assert.Empty(TripTaxiRequestReads.Pick(rows, new Dictionary<Guid, Guid> { [trip] = owner }));
        rows[0].TravellerUserId = owner;
        Assert.Equal(RequestId, TripTaxiRequestReads.Pick(rows, new Dictionary<Guid, Guid> { [trip] = owner })[trip].RequestId);
    }

    [Fact]
    public void Summary_sql_prefers_the_active_request_and_reads_through_the_traveller_index()
    {
        var sql = TripTaxiRequestReads.SummarySql;
        Assert.Contains("DISTINCT ON (q.\"TripId\")", sql);
        Assert.Contains($"(q.\"Status\" IN ({RequestStates.ActiveSqlList})) DESC, q.\"CreatedAt\" DESC", sql);
        Assert.Contains("q.\"TravellerUserId\" = ANY(@owners)", sql);
        Assert.Contains("k.\"TravellerUserId\" = r.\"TravellerUserId\"", sql);
    }

    private static string Normalize(JsonElement e) => JsonSerializer.Serialize(e);
}
