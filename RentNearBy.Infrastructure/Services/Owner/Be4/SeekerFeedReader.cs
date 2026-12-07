using RentNearBy.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Owner;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be2;

namespace RentNearBy.Infrastructure.Services.Owner.Be4;

// GET /home/seeker-feed (contract 2.6 H2, AU-20, D-23): the Seeker Home trip card, status line and plan slots.
// (1) open plans (IOutingLimitFacts, index-only) and the plans limit; (2) the chosen outing (one row over every owned or
// joined ACTIVE outing); owner only: (3) its enquiries, projected; (4) the taxi request summary; on trip: (5) the places.
// A joined viewer never gets the owner's enquiry data (FB-02): no status, no next step, no progress.
public sealed class SeekerFeedReader(
    ApplicationDbContext db, TimeProvider clock, IOutingLimitFacts facts, ISeekerLimits seekerLimits, IOutingPlacesReader places)
{
    public async Task<SeekerFeedDto> ReadAsync(Guid userId, CancellationToken ct = default)
    {
        var today = IstTime.TodayIst(clock.GetUtcNow().UtcDateTime);
        var counts = await facts.CountsAsync(userId, ct);
        var limit = (await seekerLimits.GetAsync(userId, ct)).Plans;
        var dto = new SeekerFeedDto { Slots = new SeekerSlotsDto(counts.OpenPlans, limit, counts.OpenPlans >= limit) };

        // Same order as SeekerStatusRules.Choose: start date (nulls last), end date, id; only active outings.
        var mine = db.Trips.Where(t => t.OwnerUserId == userId).Select(t => t.Id)
            .Concat(db.Set<TripMember>().Where(m => m.UserId == userId && m.Status == TripMemberStatuses.Joined).Select(m => m.TripId));
        var trip = await db.Trips.AsNoTracking()
            .Where(t => mine.Contains(t.Id) && t.State == OutingStates.Active && t.HiddenByAdminAt == null)
            .OrderBy(t => t.StartDate == null ? 1 : 0).ThenBy(t => t.StartDate).ThenBy(t => t.EndDate).ThenBy(t => t.Id)
            .FirstOrDefaultAsync(ct);
        if (trip is null) return dto;

        if (trip.OwnerUserId != userId)
        {
            dto.TripCard = await WithTodayAsync(ViewerCard(trip, today), trip, today, ct);
            return dto;
        }

        var enquiries = await db.TripEnquiries.AsNoTracking().Where(e => e.TripId == trip.Id).Select(ForRows).ToListAsync(ct);
        var taxi = await TripTaxiRequestReads.ReadAsync(db, trip, ct);
        dto.TripCard = await WithTodayAsync(TripCard(trip, enquiries, taxi, today), trip, today, ct);
        dto.Status = Status(trip.Id, enquiries);
        return dto;
    }

    // The enquiry columns the progress and the status line read; the price breakdown json and free texts stay in the table.
    private static readonly System.Linq.Expressions.Expression<Func<TripEnquiry, TripEnquiry>> ForRows = e => new TripEnquiry
    {
        Id = e.Id, TripId = e.TripId, TravellerUserId = e.TravellerUserId, OwnerUserId = e.OwnerUserId, Kind = e.Kind,
        ListingId = e.ListingId, ListingName = e.ListingName, Day = e.Day, DaysJson = e.DaysJson, CityLeg = e.CityLeg,
        CheckIn = e.CheckIn, CheckOut = e.CheckOut, ContextJson = e.ContextJson, Status = e.Status, FailReason = e.FailReason,
        ExpiresAt = e.ExpiresAt, IsUrgent = e.IsUrgent, AcceptedOfferId = e.AcceptedOfferId, AgreedTotal = e.AgreedTotal,
        ConfirmedByTravellerAt = e.ConfirmedByTravellerAt, ConfirmedByOwnerAt = e.ConfirmedByOwnerAt,
        DriverFare = e.DriverFare, AgreedFare = e.AgreedFare, BookedByTravellerAt = e.BookedByTravellerAt,
        PickupTime = e.PickupTime, StepKey = e.StepKey, CancelledAt = e.CancelledAt, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt,
    };

    // A joined viewer: the trip's own facts only (FB-02).
    public static SeekerTripCardDto ViewerCard(Trip trip, DateOnly today) => new()
    {
        State = SeekerTripStates.Of(trip.StartDate, trip.EndDate, today),
        Role = TripSharingRoles.Viewer,
        TripId = trip.Id,
        Title = trip.Title,
        DestinationName = trip.CityName,
        StartDate = trip.StartDate,
        EndDate = trip.EndDate,
    };

    // The owner's progress: a plan has two parts (stay, taxi), an event one (taxi), a ride one (stay, never a taxi). Done =
    // booked by the owner's word or confirmed; the next step is the first part not done.
    public static SeekerTripCardDto TripCard(Trip trip, IReadOnlyList<TripEnquiry> enquiries, TripTaxiRequestSummary? taxi, DateOnly today)
    {
        var hasStay = OutingKinds.HasDestination(trip.Kind);
        var hasTaxi = trip.Kind != OutingKinds.Ride;
        var stayDone = hasStay && TripViewerProjection.StayConfirmed(enquiries);
        var taxiDone = hasTaxi && TripViewerProjection.TaxiConfirmed(enquiries, taxi);
        var total = (hasStay ? 1 : 0) + (hasTaxi ? 1 : 0);
        var done = (stayDone ? 1 : 0) + (taxiDone ? 1 : 0);
        SeekerNextStepDto? next = hasStay && !stayDone
            ? new SeekerNextStepDto(TripStayDates.StepKey, SeekerNextStepKinds.Stay, trip.CityName)
            : hasTaxi && !taxiDone ? new SeekerNextStepDto(TripRowKinds.Taxi, SeekerNextStepKinds.Taxi, trip.CityName) : null;
        return new SeekerTripCardDto
        {
            State = SeekerTripStates.Of(trip.StartDate, trip.EndDate, today),
            Role = TripSharingRoles.Owner,
            TripId = trip.Id,
            Title = trip.Title,
            DestinationName = trip.CityName,
            StartDate = trip.StartDate,
            EndDate = trip.EndDate,
            Done = done,
            Total = total,
            NextStep = next,
        };
    }

    private async Task<SeekerTripCardDto> WithTodayAsync(SeekerTripCardDto card, Trip trip, DateOnly today, CancellationToken ct)
    {
        if (card.State != SeekerTripStates.OnTrip || trip.StartDate is not { } start) return card;
        card.Today = Today(await places.ReadAsync(trip.Id, ct), trip, start, today);
        return card;
    }

    // The places of today's manual day; with no days set, every place of the plan.
    public static SeekerTodayDto Today(OutingPlaces list, Trip trip, DateOnly start, DateOnly today)
    {
        var dayNumber = today.DayNumber - start.DayNumber + 1;
        var shown = list.HasDays ? list.All.Where(p => p.Day == dayNumber).ToList() : list.All.ToList();
        return new SeekerTodayDto
        {
            DayNumber = dayNumber,
            TotalDays = trip.EndDate is { } end ? end.DayNumber - start.DayNumber + 1 : 1,
            CityName = trip.CityName,
            PlaceCount = shown.Count,
            Places = shown.Select(p => new SeekerPlaceDto(p.SpotId, p.Name)).ToList(),
            PlacesSeen = null,
        };
    }

    public static SeekerStatusDto? Status(Guid tripId, IReadOnlyList<TripEnquiry> enquiries)
    {
        var rows = enquiries.Where(e => e.Kind == TripEnquiryKinds.Stay)
            .Select(e => new SeekerEnquiryFact(e.Id, e.Status, e.ListingName, e.UpdatedAt)).ToList();
        var s = SeekerStatusRules.Of(rows);
        return s is null ? null : new SeekerStatusDto(s.Kind, s.Count, s.ListingName, s.EnquiryId, tripId, s.Key);
    }
}
