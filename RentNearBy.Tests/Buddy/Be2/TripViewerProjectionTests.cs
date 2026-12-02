using System.Text.Json;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Buddy.Be2;

public class TripViewerProjectionTests
{
    private static readonly Guid TripId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid Owner = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly DateOnly Start = new(2026, 5, 16);




    private static TripEnquiry Stay(string status, string name = "Snow View Hotel") => new()
    {
        Id = Guid.NewGuid(), TripId = TripId, TravellerUserId = Owner, OwnerUserId = Guid.NewGuid(), Kind = TripEnquiryKinds.Stay,
        ListingId = Guid.Parse("77777777-0000-4000-8000-000000000001"), ListingName = name, Day = 1,
        CheckIn = Start, CheckOut = Start.AddDays(2), Status = status, AgreedTotal = 8123, ConversationId = Guid.Parse("88888888-0000-4000-8000-000000000001"),
        ContextJson = "{\"phone\":\"9876543210\"}", ExpiresAt = DateTime.UtcNow.AddDays(1), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };


    private static TripEnquiry TaxiLead(string status)
    {
        var e = Stay(status, "Hill Cabs");
        e.Kind = TripEnquiryKinds.Taxi;
        return e;
    }

    private static TripTaxiRequestSummary BookedTaxi() => new(Guid.NewGuid(), RequestStates.Booked, "booked", 1,
        new TripTaxiBookingSummary(Guid.NewGuid(), BookingStates.Booked, Start, Start.AddDays(2), "Suresh Kumar", "Dzire", 4, "Haldwani"));






    // The viewer page DTO is gone (members read GET /trips/{id}); the owner ref and the taxi block keep their allow-lists.
    [Fact]
    public void Kept_dto_types_have_only_the_allow_list_fields()
    {
        Assert.Equal(["Name", "PhotoUrl", "Username"], typeof(TripOwnerRefDto).GetProperties().Select(p => p.Name).OrderBy(x => x));
        Assert.Equal(["DriverFirstName", "PickupDate", "PickupTime", "State", "VehicleType"], typeof(TripViewerTaxiDto).GetProperties().Select(p => p.Name).OrderBy(x => x));
        Assert.Null(typeof(TripOwnerRefDto).Assembly.GetType("RentNearBy.Core.DTOs.Buddy.TripViewerDto"));
    }

    [Theory]
    [InlineData(TripPartWords.Booked, "booked")]
    [InlineData(TripPartWords.Completed, "booked")]
    [InlineData(TripPartWords.Arranging, "arranging")]
    [InlineData(TripPartWords.NotAdded, "notAdded")]
    public void Card_words(string state, string expected) => Assert.Equal(expected, TripPartWords.Card(state));
}
