using RentNearBy.Core.Models;

namespace RentNearBy.Core.Entities;

public class DeletedAccountRecord
{
    public Guid Id { get; set; }
    public Guid OriginalUserId { get; set; }
    public string PhoneNumber { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string Role { get; set; } = UserRoles.Seeker;   // UserRoles key at deletion
    public DateTime AccountCreatedAt { get; set; }
    public DateTime DeletedAt { get; set; }
    public string? Username { get; set; }

    // Latest taxi/stay identity values, copied before the listing rows are purged; gone with the row after 180 days.
    public string? DrivingLicenceNumberEnc { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? StayRegistrationTypeName { get; set; }
    public string? StayRegistrationOtherName { get; set; }
    public string? StayRegistrationNumber { get; set; }
    public string? StayGstin { get; set; }

    // Seeker carry-over for a phone that comes back (IReturningAccount); gone with the row after 180 days.
    public string? Gender { get; set; }
    public short? BirthMonth { get; set; }
    public short? BirthYear { get; set; }
    public DateTime? FriendRequestsHeldUntil { get; set; }
    // A WrongGender review open at deletion: restored on return, only an admin clears it.
    public DateTime? GenderReviewAt { get; set; }
    public Guid[] BlockedByUserIds { get; set; } = [];
    public Guid[] BannedTripIds { get; set; } = [];
    // Outings created in the 24 h before DeletedAt: they count against the returning account's daily create cap until
    // DeletedAt + 24 h (the tombstones lose their owner with the Users row).
    public short CreatesLast24h { get; set; }
}
