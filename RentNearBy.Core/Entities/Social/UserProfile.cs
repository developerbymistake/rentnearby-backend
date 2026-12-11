using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Entities.Social;

// Table "UserProfiles": one row per seeker who finished the social onboarding (row exists = profile completed).
// Gender and BirthMonth/BirthYear are written once; only the admin identity route changes them (ProfileIdentityAudit).
public class UserProfile
{
    public Guid UserId { get; set; }
    public string Gender { get; set; } = string.Empty;
    public short BirthMonth { get; set; }
    public short BirthYear { get; set; }
    public string About { get; set; } = string.Empty;
    public string[] Interests { get; set; } = [];
    public string[] Skills { get; set; } = [];
    // Traveller languages, 0..5 values of SocialCatalog.Languages (the profile rules refuse an unknown or longer list).
    public string[] Languages { get; set; } = [];
    public string? HomeCityName { get; set; }
    public string? HomeStateName { get; set; }
    // "Friends only": a non-friend sees photo, name and age only.
    public bool IsPrivate { get; set; }
    public string MessagePolicy { get; set; } = MessagePolicies.Everyone;
    public bool NotifyMessages { get; set; } = true;
    public bool NotifyFriends { get; set; } = true;
    public bool NotifyPlanUpdates { get; set; } = true;
    public bool NotifyProfileViews { get; set; } = true;
    // Settings "Trips near me": the 07:00 IST nearby digest.
    public bool NotifyNearbyTrips { get; set; } = true;
    public DateTime CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    // Last name change by the user (null = never since onboarding; the onboarding name and admin changes do not set it).
    public DateTime? NameChangedAt { get; set; }
    // Community guidelines accepted (null = never); the version is compared with SocialLimits.GuidelinesVersion.
    public DateTime? GuidelinesAcceptedAt { get; set; }
    public int GuidelinesVersion { get; set; }
    // The district the app last reported (id only, never coordinates) and when; the nearby digest skips an area older than 30 days.
    public Guid? LastDistrictId { get; set; }
    public DateTime? LastDistrictAt { get; set; }
    // IST day of the last GET /social/me; never finer than a day.
    public DateOnly? LastActiveDate { get; set; }
    // Written only in the accept / unfriend / block / deletion transaction.
    public int FriendCount { get; set; }
    // Set by WrongGender reports: while set the user joins Anyone outings only; the admin identity route clears it.
    public DateTime? GenderReviewAt { get; set; }
    public bool ShowPlusBadge { get; set; } = true;
    // The city of the last device point the server resolved (key only, never the point); change allowed after 6 hours.
    public long? EventCityKey { get; set; }
    public DateTime? EventCitySetAt { get; set; }
    // The active district of the last device point the server resolved (id only, never the point); change allowed after 6 hours.
    public Guid? OwnDistrictId { get; set; }
    public DateTime? OwnDistrictSetAt { get; set; }
}
