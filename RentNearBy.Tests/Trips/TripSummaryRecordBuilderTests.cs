using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Tests.Trips;

// CONTRACT_MCD D1: journey cars only under legs[].travel.cars, nights and local taxis grouped per city.
public class TripSummaryRecordBuilderTests
{
    private static readonly DateOnly Start = new(2026, 11, 1);
    private static readonly DateTime Now = new(2026, 10, 30, 6, 0, 0, DateTimeKind.Utc);
    private static readonly Guid TripId = Guid.Parse("cccccccc-0000-0000-0000-0000000000e1");
    private static readonly Guid Sunil = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Mohan = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");


    private static SavedJourney Journey()
    {
        var j = new SavedJourney { Id = Guid.NewGuid(), TripId = TripId, TravelDate = Start.AddDays(1), Cars = 2, People = 4, ListedTotal = 14000 };
        j.Legs.Add(new SavedJourneyLeg
        {
            Id = Guid.NewGuid(), JourneyId = j.Id, LegIndex = 1, FromName = "Haridwar", ToName = "Rishikesh",
            DriverTaxiId = Sunil, ListedFare = 4000, LastQuotedFare = 4200, LastEnquiryId = Guid.NewGuid(),
        });
        j.Legs.Add(new SavedJourneyLeg
        {
            Id = Guid.NewGuid(), JourneyId = j.Id, LegIndex = 2, FromName = "Rishikesh", ToName = "Badrinath",
            DriverTaxiId = Mohan, ListedFare = 9800, LastEnquiryId = Guid.NewGuid(),
        });
        return j;
    }

    private static Dictionary<Guid, JourneyTaxiInfo> Taxis() => new()
    {
        [Sunil] = new JourneyTaxiInfo(Sunil, Guid.NewGuid(), "Sunil Kumar", "Sedan", 4, null, "Haridwar", "new", "9876543210", null, true),
        [Mohan] = new JourneyTaxiInfo(Mohan, Guid.NewGuid(), "Mohan Bisht", "SUV", 6, null, "Joshimath", "new", "9876543211", null, true),
    };

    private static TripEnquiry SegmentRow(Guid journeyId, int car, int day, string status, int? fare) => new()
    {
        Id = Guid.NewGuid(),
        TripId = TripId,
        Kind = TripEnquiryKinds.Taxi,
        ListingId = car == 1 ? Sunil : Mohan,
        ListingName = "Taxi",
        Day = (short)day,
        DaysJson = $"[{day}]",
        CheckIn = Start.AddDays(day - 1),
        CheckOut = Start.AddDays(day),
        Status = status,
        AgreedFare = fare,
        PickupTime = "06:00",
        BookedByTravellerAt = Now,
        ConfirmedByTravellerAt = status == TripEnquiryStatuses.ConfirmedByBoth ? Now : null,
        ConfirmedByOwnerAt = status == TripEnquiryStatuses.ConfirmedByBoth ? Now : null,
        UpdatedAt = Now,
        ContextJson = $$"""{"city":"Badrinath","journeyId":"{{journeyId}}","legIndex":{{car}}}""",
    };

    private static TripEnquiry StayRow(int fromNight, int toNight, string name = "Ganga View Inn", string status = TripEnquiryStatuses.ConfirmedByBoth) => new()
    {
        Id = Guid.NewGuid(),
        TripId = TripId,
        Kind = TripEnquiryKinds.Stay,
        ListingId = Guid.NewGuid(),
        ListingName = name,
        Day = (short)fromNight,
        CheckIn = Start.AddDays(fromNight - 1),
        CheckOut = Start.AddDays(toNight),
        Status = status,
        BookedByTravellerAt = Now,
        UpdatedAt = Now,
    };

    private static TripEnquiry LocalTaxi(string daysJson, int firstDay, int lastDay, int fare) => new()
    {
        Id = Guid.NewGuid(),
        TripId = TripId,
        Kind = TripEnquiryKinds.Taxi,
        ListingId = Guid.NewGuid(),
        ListingName = "Ramesh Taxi",
        DaysJson = daysJson,
        CheckIn = Start.AddDays(firstDay - 1),
        CheckOut = Start.AddDays(lastDay),
        Status = TripEnquiryStatuses.BookedByTraveller,
        AgreedFare = fare,
        BookedByTravellerAt = Now,
        UpdatedAt = Now,
    };

    private static TripEnquiryDto Dto(TripEnquiry e, string ownerName = "")
    {
        var ctx = TripEnquiryContexts.Read(e.ContextJson);
        return new TripEnquiryDto
        {
            Id = e.Id,
            TripId = e.TripId,
            Kind = e.Kind,
            ListingId = e.ListingId,
            ListingName = e.ListingName,
            Day = e.Day,
            Days = string.IsNullOrEmpty(e.DaysJson) ? null : System.Text.Json.JsonSerializer.Deserialize<int[]>(e.DaysJson),
            CheckIn = e.CheckIn,
            CheckOut = e.CheckOut,
            Status = e.Status,
            DisplayStatus = e.Status == TripEnquiryStatuses.ConfirmedByBoth ? TripDisplayStatuses.ConfirmedByBoth : "bookedByYou",
            IsSegment = TripSegmentRows.IsSegment(e),
            Context = new TripEnquiryContextDto { JourneyId = ctx.JourneyId, JourneyLegIndex = ctx.LegIndex },
            Taxi = new TripTaxiDto { AgreedFare = e.AgreedFare, PickupTime = e.PickupTime },
            Owner = new TripOwnerPartyDto { Name = ownerName },
            UpdatedAt = e.UpdatedAt,
        };
    }




















}
