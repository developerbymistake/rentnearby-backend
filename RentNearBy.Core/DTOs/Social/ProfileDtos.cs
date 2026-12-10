using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;

namespace RentNearBy.Core.DTOs.Social;

// A person in chat and report rows. photoUrl is always the 160 face thumb. Never a phone, email or birth field.
public class SocialPersonDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
    public string? HomeCity { get; set; }
    // Male / Female / Other (the profile gender); drives the row's gender glyph.
    public string? Gender { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompletedTrips { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Level { get; set; }
}

public class LimitUseDto
{
    public int Limit { get; set; }
    public int Used { get; set; }
}

// One kind of outing: used = OPEN owned items, locked = locked items, freeLimit / paidLimit = the two catalog values.
public class ItemLimitDto
{
    public int Limit { get; set; }
    public int Used { get; set; }
    public int Locked { get; set; }
    public int FreeLimit { get; set; }
    public int PaidLimit { get; set; }
}

// /social/me.limits: the ONE source of numbers and planState for the app (the limit gate never calls another route).
// joinRequests = my Waiting join requests against SeekerOpenJoinRequests. planState = an OwnerPlanCardStates value.
// nearMe = the Near me key as the server grants it (true for everyone while payment is off); womenOnlyOpen = the caller
// owns an open women-only outing (it locks when the paid plan ends).
public class SocialLimitsDto
{
    public ItemLimitDto Plans { get; set; } = new();
    public ItemLimitDto Events { get; set; } = new();
    public ItemLimitDto Rides { get; set; } = new();
    public LimitUseDto JoinRequests { get; set; } = new();
    public string PlanState { get; set; } = string.Empty;
    public bool GenderOnlyTrips { get; set; }
    public bool WomenOnlyOpen { get; set; }
    public bool NearMe { get; set; }
    public bool TravelMode { get; set; }
    public bool ProfileViews { get; set; }
    public bool GroupChat { get; set; }
    public bool PeopleSearch { get; set; }
    public bool CanUpgrade { get; set; }
}

public class ChatUnreadDto
{
    public int People { get; set; }
    public int Trips { get; set; }
    public int Requests { get; set; }
    public int Official { get; set; }
    public int Total { get; set; }
}

// /social/me.counts. friends = the stored FriendCount; friendRequests = received and pending; joinRequests = waiting on my
// outings (capped at 100); invites = waiting for me; profileViews = views of the last 30 days; joinedPlans / joinedEvents / joinedRides =
// active outings of others where I am a joined member (the "Joined" tab of /trips/mine per kind, capped at 100 together).
public class SocialMeCountsDto
{
    public int Friends { get; set; }
    public int FriendRequests { get; set; }
    public int JoinRequests { get; set; }
    public int Invites { get; set; }
    public ChatUnreadDto ChatUnread { get; set; } = new();
    public int ProfileViews { get; set; }
    public int JoinedPlans { get; set; }
    public int JoinedEvents { get; set; }
    public int JoinedRides { get; set; }
}

// /social/me.plus. showBadge = the user's own switch (PUT /social/me/plus-badge).
public class PlusStateDto
{
    public bool IsPlus { get; set; }
    public bool ShowBadge { get; set; }
}

public class ProfilePhotoDto
{
    public int Position { get; set; }
    public string Url { get; set; } = string.Empty;
}

public sealed class UserPhotoItem
{
    public Guid Id { get; set; }
    public short Position { get; set; }
    public string Url { get; set; } = string.Empty;
}

// Own profile only: the one DTO that carries birth month and year (never shown to others).
public class MyProfileDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    // When the name may change again (UTC); null = it may change now.
    public DateTime? NameChangeAllowedAt { get; set; }
    public string? Username { get; set; }
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
    public string Gender { get; set; } = string.Empty;
    public int BirthMonth { get; set; }
    public int BirthYear { get; set; }
    public string? HomeCity { get; set; }
    public string? HomeState { get; set; }
    public string About { get; set; } = string.Empty;
    public List<string> Interests { get; set; } = [];
    public List<string> Skills { get; set; } = [];
    public List<string> Languages { get; set; } = [];
    public bool IsPrivate { get; set; }
    public string MessagePolicy { get; set; } = string.Empty;
    public bool NotifyMessages { get; set; }
    public bool NotifyFriends { get; set; }
    public bool NotifyPlanUpdates { get; set; }
    public bool NotifyNearbyTrips { get; set; } = true;
    public bool NotifyProfileViews { get; set; }
    // Travel level: Users.CompletedTripsCount and its level 0..6 (computed, never stored).
    public int CompletedTrips { get; set; }
    public int Level { get; set; }
}

// GET /social/me: at most 3 SQL statements, under 2 KB. No friend quota (GET /friends/quota) and no static catalog
// (Interests / Skills / AboutExamples ship in the app).
public class SocialMeDto
{
    // True only when the current version of the community guidelines was accepted.
    public bool GuidelinesAccepted { get; set; }
    public string FaceStatus { get; set; } = FaceStatuses.None;
    public int PhotoCount { get; set; }
    // True while create and join need a verified photo check: the app then shows its sheet at the tap.
    public bool FaceGate { get; set; }
    public MyProfileDto? Profile { get; set; }
    public SocialLimitsDto Limits { get; set; } = new();
    public SocialMeCountsDto Counts { get; set; } = new();
    public PlusStateDto Plus { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CityKeyNameDto? EventCity { get; set; }
    // The viewer's own district (an active one): the area of the events he sees.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DistrictRefDto? EventDistrict { get; set; }
    public DateTime ServerNow { get; set; }
}

// the Plus badge. No counts, no level, no mutuals, no plans. A "Friends only" profile seen by a non-friend: photo, name and age
// only, privateProfile true, and homeCity / about / interests / skills absent.
public class TravellerProfileDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
    public int? Age { get; set; }
    public bool Plus { get; set; }
    public FriendStateDto Friend { get; set; } = new();
    public bool PrivateProfile { get; set; }
    public bool Verified { get; set; }
    public List<ProfilePhotoDto> Photos { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HomeCity { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? About { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Interests { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Skills { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Languages { get; set; }
}

public class SocialOnboardingRequest
{
    public string? Gender { get; set; }
    public int? BirthMonth { get; set; }
    public int? BirthYear { get; set; }
    public List<string>? Interests { get; set; }
    public List<string>? Skills { get; set; }
    public List<string>? Languages { get; set; }
    public string? About { get; set; }
    public string? HomeCityName { get; set; }
    public string? HomeStateName { get; set; }
}

// Absent = keep. Gender / birth present = IdentityLocked. A different name inside 14 days of the last change = 409 NameChangeTooSoon.
public class UpdateSocialProfileRequest
{
    public string? Name { get; set; }
    public string? About { get; set; }
    public List<string>? Interests { get; set; }
    public List<string>? Skills { get; set; }
    public List<string>? Languages { get; set; }
    public string? HomeCityName { get; set; }
    public string? HomeStateName { get; set; }
    public string? Gender { get; set; }
    public int? BirthMonth { get; set; }
    public int? BirthYear { get; set; }
}

// PUT /social/me/privacy. Absent = keep. messagePolicy: Everyone | Friends.
public class UpdatePrivacyRequest
{
    public bool? IsPrivate { get; set; }
    public string? MessagePolicy { get; set; }
    public bool? NotifyMessages { get; set; }
    public bool? NotifyFriends { get; set; }
    public bool? NotifyPlanUpdates { get; set; }
    public bool? NotifyNearbyTrips { get; set; }
    public bool? NotifyProfileViews { get; set; }
}

// PUT /social/me/area: the district the app is in (id only, never coordinates). Feeds only the nearby digest.
public class UpdateAreaRequest
{
    public Guid DistrictId { get; set; }
}

public class AreaDto
{
    public Guid DistrictId { get; set; }
    public DateTime UpdatedAt { get; set; }
}

// PUT /social/me/event-city: the device point, once, in a body. Only the resolved city key and district id are stored.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class EventCityRequest
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

// eventCity = the stored city after the call. changeAvailableAt = when a different city may be stored (6 h rule).
// district = the own district stored after the call. inDistrict = the device point lies in an active district.
public class EventCityDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DistrictRefDto? District { get; set; }
    public bool InDistrict { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CityKeyNameDto? EventCity { get; set; }
    public bool Available { get; set; }
    public bool WithinGuard { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ChangeAvailableAt { get; set; }
}

// PUT /social/me/plus-badge.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PlusBadgeRequest
{
    public bool Show { get; set; }
}

public class AdminIdentityRequest
{
    // The admin may change the name at any time; it never starts the user's 14-day name lock.
    public string? Name { get; set; }
    public string? Gender { get; set; }
    public int? BirthMonth { get; set; }
    public int? BirthYear { get; set; }
    public string Reason { get; set; } = string.Empty;
}

// Admin-only answer of PUT /admin/users/{id}/identity.
public class AdminIdentityDto
{
    public string Name { get; set; } = string.Empty;
    public string Gender { get; set; } = string.Empty;
    public int BirthMonth { get; set; }
    public int BirthYear { get; set; }
}
