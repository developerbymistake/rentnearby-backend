using RentNearBy.Core.Models;

namespace RentNearBy.Core.Entities;

public class User
{
    public Guid Id { get; set; }
    public string PhoneNumber { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Username { get; set; }
    // Male / Female / Other, chosen at account creation (null only for rows made without that route). The profile row copies it.
    public string? Gender { get; set; }
    // Birth month and year, 18+, saved at account creation like Gender (both or neither).
    public short? BirthMonth { get; set; }
    public short? BirthYear { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsPhoneVerified { get; set; } = false;
    // Last saved feedback (one a week). Written only by FeedbackService's SQL; clearing feedback never resets it.
    public DateTime? LastFeedbackAt { get; set; }
    public bool HasUsedPhoneChange { get; set; } = false;
    public bool RoleCorrectionUsed { get; set; } = false;
    public bool IsContactVisible { get; set; } = false;
    public Guid RoleId { get; set; } = UserRoles.SeekerId;
    public DateTime? RoleConfirmedAt { get; set; }
    // HMAC(PlayBilling:AccountIdSalt, Id) sent to Play as obfuscatedAccountId; written once, never changed.
    public string? PlayAccountKey { get; set; }
    // The ONE hold: blocks new outbound contact (friend request, join request, new chat, new public outing) until this time.
    public DateTime? FriendRequestsHeldUntil { get; set; }
    // Written only by the raw SQL of UserPhotoHandlers and AdminUserPhotoHandlers; url null + updatedAt set = removed by the admin.
    public string? ProfilePhotoUrl { get; set; }
    public string? ProfilePhotoPath { get; set; }
    public DateTime? ProfilePhotoUpdatedAt { get; set; }
    // Photo check (FaceStatuses); written only by the face SQL and the photo-change reset, never by SaveChanges. Only Verified opens the gate.
    public string FaceStatus { get; set; } = FaceStatuses.None;
    public DateTime? FaceVerifiedAt { get; set; }
    // Lifetime counters (admin only). Written only by TripCompletionCounter with an atomic +1; never decreases.
    public int CompletedTripsCount { get; set; }
    public int CompletedBookingsCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Role Role { get; set; } = null!;
}
