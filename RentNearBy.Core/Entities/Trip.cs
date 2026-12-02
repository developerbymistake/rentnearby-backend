using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Entities;

// Table "Trips": one row = one plan (Kind P) or one event (Kind E). Kind, Visibility, JoinGender and CityKey are written
// once at insert; no UPDATE names them.
public class Trip
{
    public Guid Id { get; set; }
    // Null only on the tombstone of a deleted account (State D).
    public Guid? OwnerUserId { get; set; }
    public string Kind { get; set; } = OutingKinds.Plan;
    public string State { get; set; } = OutingStates.Active;
    public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
    public string JoinGender { get; set; } = JoinGenders.Anyone;
    public string Title { get; set; } = string.Empty;
    public string About { get; set; } = string.Empty;
    // Atlas city key = Wikidata item number.
    public long CityKey { get; set; }
    public string CityName { get; set; } = string.Empty;
    public string? StateName { get; set; }
    public double CityLatitude { get; set; }
    public double CityLongitude { get; set; }
    // Main DB district by point-in-polygon; null = outside every active district.
    public Guid? DistrictId { get; set; }
    // Plans only: X exact, R rough. Null for an event.
    public string? DateMode { get; set; }
    // Exact plan: the dates; EndDate is the leaving day (nights = End - Start). Event: both = the IST day of EventAt.
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public short? WindowMonths { get; set; }
    public DateOnly? WindowUntil { get; set; }
    public DateTime? EventAt { get; set; }
    public string? PlaceName { get; set; }
    public string? PlaceDetail { get; set; }
    // Source id of the verified venue (Atlas spot id or the search id), never the signed placeRef token.
    public string? PlaceRef { get; set; }
    public double? PlaceLatitude { get; set; }
    public double? PlaceLongitude { get; set; }
    // Written by OutingClock on create and on every date change.
    public DateTime EndsAt { get; set; }
    public short Seats { get; set; }
    // Joined members, the owner not counted. Only IOutingSeats writes it.
    public short MemberCount { get; set; }
    public short? Adults { get; set; }
    public short? Children { get; set; }
    public Guid InviteCode { get; set; }
    public DateTime InviteCodeExpiresAt { get; set; }
    public short InviteLinkUses { get; set; }
    // App-generated id of the first create; a replay of the same create returns this row.
    public Guid? ClientTripId { get; set; }
    public int EditVersion { get; set; } = 1;
    public int PlacesVersion { get; set; }
    // Subscription lock; written only by IOutingLockReconcile.
    public DateTime? LockedAt { get; set; }
    public DateTime? HiddenByAdminAt { get; set; }
    public DateTime? NearbyNotifiedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    // Set once when this trip raised the owner's CompletedTripsCount (TripCompletionCounter).
    public DateTime? CompletionCountedAt { get; set; }
    public DateTime? MutedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public string? SummaryJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public User? User { get; set; }
}
