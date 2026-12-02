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






    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static TripTaxiRequestSummary Collecting() => new(Guid.NewGuid(), RequestStates.Collecting, "collecting", 1);

    [Fact]
    public void Request_joined_member_sees_no_stay_or_taxi_until_confirmed()
    {
        var enquiries = new[] { Stay(TripEnquiryStatuses.Asked) };
        var visible = TripViewerProjection.Visible(true, enquiries, Collecting());

        Assert.False(visible.Stay);
        Assert.False(visible.Taxi);
        Assert.Empty(visible.Enquiries);
        Assert.Null(visible.TaxiRequest);
        Assert.True(TripAccessRules.DetailsLocked(true, visible.Stay, visible.Taxi));
    }

    [Fact]
    public void Request_joined_member_gets_each_block_on_its_own_confirmation()
    {
        var stayOnly = TripViewerProjection.Visible(true, [Stay(TripEnquiryStatuses.ConfirmedByBoth)], Collecting());
        Assert.True(stayOnly.Stay);
        Assert.False(stayOnly.Taxi);
        Assert.Single(stayOnly.Enquiries);
        Assert.Null(stayOnly.TaxiRequest);

        var taxiOnly = TripViewerProjection.Visible(true, [Stay(TripEnquiryStatuses.Offered)], BookedTaxi());
        Assert.False(taxiOnly.Stay);
        Assert.True(taxiOnly.Taxi);
        Assert.Empty(taxiOnly.Enquiries);
        Assert.NotNull(taxiOnly.TaxiRequest);

        var both = TripViewerProjection.Visible(true, [Stay(TripEnquiryStatuses.BookedByTraveller)], BookedTaxi());
        Assert.True(both.Stay && both.Taxi);
        Assert.False(TripAccessRules.DetailsLocked(true, both.Stay, both.Taxi));
    }

    [Fact]
    public void A_hidden_taxi_lead_is_dropped_while_the_confirmed_stay_stays()
    {
        var visible = TripViewerProjection.Visible(true, [Stay(TripEnquiryStatuses.ConfirmedByBoth), TaxiLead(TripEnquiryStatuses.FareSent)], null);
        Assert.Equal([TripEnquiryKinds.Stay], visible.Enquiries.Select(e => e.Kind));
    }

    [Fact]
    public void Other_members_always_get_both_blocks_and_every_row()
    {
        var enquiries = new[] { Stay(TripEnquiryStatuses.Asked), TaxiLead(TripEnquiryStatuses.FareSent) };
        var request = Collecting();
        var visible = TripViewerProjection.Visible(false, enquiries, request);
        Assert.True(visible.Stay && visible.Taxi);
        Assert.Equal(2, visible.Enquiries.Count);
        Assert.Same(request, visible.TaxiRequest);
        Assert.False(TripAccessRules.DetailsLocked(false, visible.Stay, visible.Taxi));
    }

    [Fact]
    public void A_legacy_booked_taxi_lead_confirms_the_taxi_and_an_open_or_cancelled_one_does_not()
    {
        Assert.True(TripViewerProjection.TaxiConfirmed([TaxiLead(TripEnquiryStatuses.ConfirmedByBoth)], null));
        Assert.False(TripViewerProjection.TaxiConfirmed([TaxiLead(TripEnquiryStatuses.FareSent)], null));
        var cancelled = new TripTaxiRequestSummary(Guid.NewGuid(), RequestStates.Cancelled, "cancelled", 1,
            new TripTaxiBookingSummary(Guid.NewGuid(), BookingStates.Cancelled, Start, Start, "Suresh", "Dzire", 4, "X"));
        Assert.False(TripViewerProjection.TaxiConfirmed([], cancelled));
    }

    [Fact]
    public void Stay_is_confirmed_only_by_a_booked_stay_row()
    {
        Assert.True(TripViewerProjection.StayConfirmed([Stay(TripEnquiryStatuses.ConfirmedByBoth)]));
        Assert.True(TripViewerProjection.StayConfirmed([Stay(TripEnquiryStatuses.BookedByTraveller)]));
        Assert.False(TripViewerProjection.StayConfirmed([Stay(TripEnquiryStatuses.Asked)]));
        Assert.False(TripViewerProjection.StayConfirmed([TaxiLead(TripEnquiryStatuses.ConfirmedByBoth)]));
    }

    [Fact]
    public void Taxi_block_reads_not_added_arranging_booked_and_completed()
    {
        Assert.Equal(TripPartWords.NotAdded, TripViewerProjection.Taxi([], null).State);
        Assert.Null(TripViewerProjection.Taxi([], null).VehicleType);
        Assert.Equal(TripPartWords.Arranging, TripViewerProjection.Taxi([], Collecting()).State);
        Assert.Equal(TripPartWords.Arranging, TripViewerProjection.Taxi([TaxiLead(TripEnquiryStatuses.Asked)], null).State);
        var booked = TripViewerProjection.Taxi([], BookedTaxi());
        Assert.Equal((TripPartWords.Booked, "Dzire", "Suresh", (DateOnly?)Start), (booked.State, booked.VehicleType, booked.DriverFirstName, booked.PickupDate));
        var done = new TripTaxiRequestSummary(Guid.NewGuid(), RequestStates.Completed, "completed", 1,
            new TripTaxiBookingSummary(Guid.NewGuid(), BookingStates.Completed, Start, Start, "Suresh", "Dzire", 4, "X"));
        Assert.Equal(TripPartWords.Completed, TripViewerProjection.Taxi([], done).State);
    }

    [Fact]
    public void Taxi_block_never_leaks_the_driver_surname_place_ids_or_contact()
    {
        var taxi = new TripTaxiRequestSummary(Guid.Parse("66666666-0000-4000-8000-000000000001"), RequestStates.Booked, "booked", 3,
            new TripTaxiBookingSummary(Guid.Parse("55555555-0000-4000-8000-000000000001"), BookingStates.Booked, Start, Start.AddDays(2),
                "Suresh Kumar", "Dzire", 4, "Haldwani"));
        var json = JsonSerializer.Serialize(TripViewerProjection.Taxi([Stay(TripEnquiryStatuses.ConfirmedByBoth)], taxi), Web);
        string[] forbidden = ["phone", "fare", "price", "66666666", "55555555", "Kumar", "Haldwani", "plate", "listingId", "conversationId"];
        foreach (var f in forbidden) Assert.DoesNotContain(f, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Money_cards_default_to_settled_and_carry_day_today()
    {
        var none = TripViewerProjection.Card(null, Start, 3, Start.AddDays(1));
        Assert.False(none.HasExpenses);
        Assert.True(none.Settled);
        Assert.Equal(2, none.DayToday);
        Assert.Equal(3, TripViewerProjection.Card(null, Start, 3, Start.AddDays(9)).DayToday);
        Assert.Equal(1, TripViewerProjection.Card(null, null, 3, Start).DayToday);

        var money = new TripMoneyCard(TripId, true, 9000, 2, 4500, 1, false);
        var card = TripViewerProjection.Card(money, Start, 3, Start);
        Assert.Equal((true, 9000L, 4500, 1, false), (card.HasExpenses, card.Spent, card.MyShare, card.OpenPayments, card.Settled));
        var shared = TripViewerProjection.SharedCard(money);
        Assert.Equal((true, 9000L, 4500, 1, false), (shared.HasExpenses, shared.Spent, shared.MyShare, shared.OpenPayments, shared.Settled));
        Assert.True(TripViewerProjection.SharedCard(null).Settled);
    }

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
