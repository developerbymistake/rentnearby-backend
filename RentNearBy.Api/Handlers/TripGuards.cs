using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Shared server gates of the trip journey: every forward move calls these (the app can be bypassed, the server cannot).
public static class TripGuards
{
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);

    // ---------- trip not completed ----------

    // A completed outing takes no forward move; a deleted one is not found.
    public static IResult? TripNotCompleted(Trip trip)
        => trip.State == OutingStates.Deleted ? ErrorResponse(404, "Trip not found", SocialErrorTypes.TripNotFound)
            : trip.State == OutingStates.Completed ? CompletedError() : null;

    // One query by trip id; a null trip id (trip-less row) is not blocked.
    public static async Task<IResult?> TripNotCompletedAsync(ApplicationDbContext db, Guid? tripId)
    {
        if (tripId is not { } id) return null;
        var state = await db.Trips.AsNoTracking().Where(t => t.Id == id).Select(t => t.State).FirstOrDefaultAsync();
        return state == OutingStates.Completed ? CompletedError() : null;
    }

    private static IResult CompletedError()
        => ConflictResponse("This trip is complete. Plan changes are off.", TripEnquiryErrorTypes.TripCompleted);

    // Row lock of the trip: parallel accepts and sends on one trip run one after the other. Call inside a transaction.
    // NO KEY: the lock never blocks the inserts of child rows (members, enquiries) that reference the trip.
    public static async Task LockTripAsync(ApplicationDbContext db, Guid tripId)
        => await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Trips\" WHERE \"Id\" = {tripId} FOR NO KEY UPDATE");

    // The same lock, and the fresh row it guards (null = gone).
    public static async Task<Trip?> LockTripRowAsync(ApplicationDbContext db, Guid tripId)
        => await db.Trips.FromSqlInterpolated($"SELECT * FROM \"Trips\" WHERE \"Id\" = {tripId} FOR NO KEY UPDATE")
            .AsNoTracking().FirstOrDefaultAsync();

    // ---------- listing approved ----------

    public static bool ListingLive(bool isDeleted, string status, string approvedStatus) => !isDeleted && status == approvedStatus;

    // 409 ListingNotAvailable unless the stay or taxi is still Approved and not deleted (host side forward actions).
    public static async Task<IResult?> ListingApprovedAsync(ApplicationDbContext db, string kind, Guid listingId)
    {
        var live = kind == TripEnquiryKinds.Taxi
            ? await db.TaxiListings.AsNoTracking().AnyAsync(t => t.Id == listingId && !t.IsDeleted && t.Status == TaxiStatuses.Approved)
            : await db.StayListings.AsNoTracking().AnyAsync(s => s.Id == listingId && !s.IsDeleted && s.Status == StayStatuses.Approved);
        return live ? null : ConflictResponse("This listing is not available any more.", TripEnquiryErrorTypes.ListingNotAvailable);
    }

    // ---------- step: one stay step per plan ----------

    // Null = the step key fits the kind; else the reason (400 StepMismatch). A plan has one city, so stays have one step.
    public static string? StepMismatch(string? stepKey, string kind) => kind switch
    {
        TripShortlistKinds.Stay => TripStayDates.IsStepKey(stepKey) ? null : "This step is not for a stay.",
        _ => "This step does not fit.",
    };

    public static IResult StepMismatchError(string message) => BadRequestResponse(message, TripEnquiryErrorTypes.StepMismatch);

    public static IResult StepClosedError()
        => ConflictResponse("This step is already settled. Reopen it to ask hosts.", TripEnquiryErrorTypes.StepClosed);

    public static IResult StepFullError() => ConflictResponse(TripBulkRules.StepFullMessage, TripEnquiryErrorTypes.StepFull);

    // 409 StepFull with data: which case, the numbers and the asks the traveller can withdraw.
    public static IResult StepFullError(TripStepSlots slots, string fullCase, IEnumerable<TripEnquiry> stepRows, DateTime nowUtc)
        => ErrorResponse(409, TripBulkRules.StepFullMessageOf(fullCase), TripEnquiryErrorTypes.StepFull, StepFullData(slots, fullCase, stepRows, nowUtc));

    public static StepFullDto StepFullData(TripStepSlots slots, string fullCase, IEnumerable<TripEnquiry> stepRows, DateTime nowUtc)
    {
        var open = stepRows.Where(x => TripEnquiryStatuses.IsOpen(x.Status)).OrderBy(x => x.CreatedAt).ToList();
        static StepFullAskDto Ask(TripEnquiry x) => new() { EnquiryId = x.Id, ListingId = x.ListingId, ListingName = x.ListingName, AskedAt = x.CreatedAt };
        return new StepFullDto
        {
            Case = fullCase,
            Counted = slots.Counted,
            Quiet = slots.Quiet,
            Shortlisted = slots.Shortlisted,
            Free = slots.Free,
            MaxCounted = TripStepSlotRules.MaxCounted,
            MaxTotal = TripStepSlotRules.MaxTotal,
            NextQuietAt = slots.NextQuietAt,
            QuietAsks = open.Where(x => TripQuietRules.IsQuiet(x, nowUtc)).Select(Ask).ToList(),
            WaitingAsks = open.Where(x => !TripQuietRules.IsQuiet(x, nowUtc) && TripEnquiryStatuses.IsUnconfirmed(x.Status)).Select(Ask).ToList(),
        };
    }

    public static TripStepSlotsDto SlotsDto(string stepKey, TripStepSlots s) => new()
    {
        StepKey = stepKey,
        Counted = s.Counted,
        Quiet = s.Quiet,
        Shortlisted = s.Shortlisted,
        Free = s.Free,
        MaxCounted = TripStepSlotRules.MaxCounted,
        MaxTotal = TripStepSlotRules.MaxTotal,
        NextQuietAt = s.NextQuietAt,
    };

    // Open rows of one step (any kind), read under the caller's trip lock.
    public static async Task<List<TripEnquiry>> OpenStepRowsAsync(ApplicationDbContext db, Guid tripId, string stepKey)
        => await db.TripEnquiries.AsNoTracking()
            .Where(x => x.TripId == tripId && x.StepKey == stepKey && TripEnquiryStatuses.Open.Contains(x.Status))
            .ToListAsync();

    // ---------- shortlist ownership ----------

    // The caller's own Active row for this trip, step and listing (the trip is already the caller's).
    public static async Task<bool> ActiveShortlistRowAsync(ApplicationDbContext db, Guid tripId, Guid callerId, string stepKey, Guid listingId)
        => await db.TripShortlistItems.AsNoTracking().AnyAsync(x => x.TripId == tripId && x.TravellerUserId == callerId
            && x.StepKey == stepKey && x.ListingId == listingId && x.State == TripShortlistStates.Active);

    // Of the requested listings, those that do not have an Active shortlist row of the caller (exempt = already open rows of the step).
    public static async Task<List<Guid>> NotShortlistedAsync(
        ApplicationDbContext db, Guid tripId, Guid callerId, string stepKey, IReadOnlyCollection<Guid> listingIds, IReadOnlySet<Guid> exempt)
    {
        var active = await db.TripShortlistItems.AsNoTracking()
            .Where(x => x.TripId == tripId && x.TravellerUserId == callerId && x.StepKey == stepKey
                && x.State == TripShortlistStates.Active && listingIds.Contains(x.ListingId))
            .Select(x => x.ListingId).ToListAsync();
        var have = active.ToHashSet();
        return listingIds.Where(id => !have.Contains(id) && !exempt.Contains(id)).ToList();
    }

    // Reasons the server itself closes a shortlist row with (the 72 h clock, an admin take-down): the app may still hold the row
    // as active, so a send naming it skips that host instead of refusing the whole batch.
    public static readonly string[] ServerCloseReasons = [TripShortlistClosedReasons.NoReply, TripShortlistClosedReasons.Unavailable];

    // Of the listings without an Active row, those whose row on this step the server closed.
    public static async Task<HashSet<Guid>> ServerClosedAsync(
        ApplicationDbContext db, Guid tripId, Guid callerId, string stepKey, IReadOnlyCollection<Guid> listingIds)
        => (await db.TripShortlistItems.AsNoTracking()
            .Where(x => x.TripId == tripId && x.TravellerUserId == callerId && x.StepKey == stepKey
                && x.State == TripShortlistStates.Closed && x.ClosedReason != null && ServerCloseReasons.Contains(x.ClosedReason)
                && listingIds.Contains(x.ListingId))
            .Select(x => x.ListingId).ToListAsync()).ToHashSet();

    // A listing never shortlisted on the step (or removed by the traveller) refuses the send; one the server closed is skipped.
    public static (bool Refuse, List<Guid> Skip) ShortlistGaps(IReadOnlyCollection<Guid> missing, IReadOnlySet<Guid> serverClosed)
        => missing.Any(id => !serverClosed.Contains(id)) ? (true, []) : (false, missing.ToList());

    public static IResult NotShortlistedError()
        => ConflictResponse("Add these to your shortlist first.", TripEnquiryErrorTypes.NotShortlisted);

    // ---------- idempotent replay ----------

    // A replayed id counts only for a row of the same trip, step and kind that is still open and under 24 h old; any other row
    // that holds the id for a listing (the id is unique per traveller and listing) makes that listing "stale": it is sent as new
    // with no request id stored.
    public static (List<TripEnquiry> Replay, HashSet<Guid> StaleListings) SplitReplay(
        IEnumerable<TripEnquiry> rows, Guid tripId, string kind, string? stepKey, DateTime nowUtc)
    {
        var replay = new List<TripEnquiry>();
        var stale = new HashSet<Guid>();
        foreach (var row in rows)
        {
            var valid = row.TripId == tripId && row.Kind == kind && row.StepKey == stepKey
                && TripEnquiryStatuses.IsOpen(row.Status) && nowUtc - row.CreatedAt <= ReplayWindow;
            if (valid) replay.Add(row);
            else stale.Add(row.ListingId);
        }
        return (replay, stale);
    }

    // ---------- nights ----------

    // An open row stands for the request only when its nights contain every requested night.
    public static bool CoversNights(TripEnquiry open, DateOnly checkIn, DateOnly checkOut)
        => open.CheckIn is { } a && open.CheckOut is { } b && a <= checkIn && checkOut <= b;

    // ---------- step cap ----------

    // Open rows of the step plus the rows this send adds must stay within the shortlist cap (3).
    public static bool StepHasRoomFor(int openInStep, int newRows) => openInStep + newRows <= TripExecutionRules.MaxShortlistPerStep;
}
