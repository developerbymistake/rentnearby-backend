using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Core.DTOs.Outings;

// Wire DTOs of plans and events (frozen contract, LANES 2.1). JSON is camelCase. Request DTOs refuse unknown members, so
// an immutable field in a body (isPublic, joinGender in a PUT) is a 400, never an ignored field. A member the contract
// calls "absent" is null here and left out of the JSON. Never in any of these: phone, email, birth date, coordinates of a
// person, a district id.
// Lists answer PageDto<T> {items, nextCursor} (DTOs.Buddy): keyset only, nextCursor null at the end, no totals.

// ---------------------------------------------------------------------------------------------------------------- shared

public class GeoPointDto
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class CityRefDto
{
    public long Key { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? State { get; set; }
}

// PUT /social/me/event-city answer and /social/me.eventCity.
public class CityKeyNameDto
{
    public long Key { get; set; }
    public string Name { get; set; } = string.Empty;
}

// A person as any other person may see him. photoUrl is the 160 face thumb. plus = entitled AND ShowPlusBadge.
// activeLine = "active today" | "active this week" | null. username is sent only to friends.
public class PersonLiteDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
    public int? Age { get; set; }
    public string? HomeCity { get; set; }
    public int Level { get; set; }
    public bool Plus { get; set; }
    public string? ActiveLine { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }
}

// ------------------------------------------------------------------------------------------------------- create and edit

// Request `when` of a plan: {mode:"exact", startDate, endDate} | {mode:"rough", months}.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class WhenRequest
{
    public string? Mode { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int? Months { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class DevicePointRequest
{
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class MeetPointRequest
{
    public string? Name { get; set; }
    public string? Detail { get; set; }
    public string? Landmark { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

// POST /trips. Plan: cityKey + when (+ spotId of that city). Ride: cityKey (+ spotId) + eventAt + meet. Event: eventAt (ISO-8601 with offset) + cityKey (the venue is that city) + devicePoint
// (used once for the district proof, never stored, never logged). No raw place name or pin.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class CreateTripRequest
{
    public Guid ClientTripId { get; set; }
    public string? Kind { get; set; }
    public string? Title { get; set; }
    public string? About { get; set; }
    public int Seats { get; set; }
    public string? JoinGender { get; set; }
    public string? Visibility { get; set; }
    public long? CityKey { get; set; }
    public WhenRequest? When { get; set; }
    public DateTimeOffset? EventAt { get; set; }
    public DevicePointRequest? DevicePoint { get; set; }
    public string? SpotId { get; set; }
    public MeetPointRequest? Meet { get; set; }
}

// PUT /trips/{id}. Nothing else: plan dates are written only by PUT /trips/{id}/travel; kind, visibility, joinGender and
// the city and venue never change.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class UpdateTripRequest
{
    public int Version { get; set; }
    public string? Title { get; set; }
    public string? About { get; set; }
    public int? Seats { get; set; }
    public DateTimeOffset? EventAt { get; set; }
}

// POST /trips/cities/district (body = NearestCityRequest): the live catalog cities inside the district of the point.
// district is absent (and items empty) when the point is in no active district.
public class DistrictCitiesDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? District { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DistrictId { get; set; }
    public List<TripCityDto> Items { get; set; } = [];
}

// POST /trips/cities/nearest (a device point never travels in a query string).
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class NearestCityRequest
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class NearestCityDto
{
    public bool Available { get; set; }
    public bool WithinGuard { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CityRefDto? City { get; set; }
}

// PUT /trips/{id}/travel: the ONLY writer of plan dates after create (exact or rough) + party. Answers OutingPageDto.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class TravelRequest
{
    public WhenRequest? When { get; set; }
    public int Adults { get; set; }
    public int Children { get; set; }
    public int Version { get; set; }
}

// ------------------------------------------------------------------------------------------------------------ card, page

// {mode:"exact", startDate, endDate} | {mode:"rough", months, windowUntil} | {mode:"at", eventAt}.
public class OutingWhenDto
{
    public string Mode { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? StartDate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? EndDate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Months { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? WindowUntil { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? EventAt { get; set; }
}

// The spot a plan or a ride is made on.
public class OutingSpotDto
{
    public string SpotId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

// Feed, mine, joined, past, link preview, invites: safe for a non-member. seatsLeft = Seats - MemberCount; goingCount =
// MemberCount + 1 (the owner is counted). locked / lockReason exist ONLY when myState = "owner"; readOnly exists for
// everyone else (true when locked, hidden or completed) and never says why.
public class OutingCardDto
{
    public Guid TripId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public CityRefDto City { get; set; } = new();
    public OutingWhenDto When { get; set; } = new();
    public string? PlaceName { get; set; }
    public int Seats { get; set; }
    public int SeatsLeft { get; set; }
    public int GoingCount { get; set; }
    public string JoinGender { get; set; } = string.Empty;
    public string Visibility { get; set; } = string.Empty;
    public PersonLiteDto Owner { get; set; } = new();
    public string MyState { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Locked { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockReason { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReadOnly { get; set; }
    public DateTime CreatedAt { get; set; }
    // One cover photo of the card (the plan's spot, else the first chosen place, else the city); absent = the app draws its own art.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverUrl { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutingSpotDto? Spot { get; set; }
    // My Trips "mine" tab only.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WaitingRequests { get; set; }
    // Rides only: where the riders meet.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetName { get; set; }
}

// The meeting point of a ride.
public class OutingMeetDto
{
    public string Name { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }
    public string Landmark { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class OutingPlaceLineDto
{
    public string Name { get; set; } = string.Empty;
    public string? Detail { get; set; }
}

// canJoin: true only for a friend of the owner on a friends outing that is open, has a seat and passes the gender rule
// (ONE tap joins, no request). notOpenReason: full | gender | requestsFull | closed | askAgainLater | cannotRejoin.
public class OutingViewerDto
{
    public string Role { get; set; } = string.Empty;
    public bool CanRequest { get; set; }
    public bool CanJoin { get; set; }
    public bool CanCancelRequest { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotOpenReason { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AvailableAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? InviteMemberId { get; set; }
}

// No ids: a visitor learns faces only. Blocked users are left out.
public class GoingFaceDto
{
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
}

// ABSENT for a visitor and an invitee. waitingRequests is filled for the owner only. adults / children null = not set yet.
public class OutingMemberBlockDto
{
    public Guid ChatRoomId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ChatOpenUntil { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WaitingRequests { get; set; }
    public int PlacesCount { get; set; }
    public int PlacesVersion { get; set; }
    public int ExpenseCount { get; set; }
    public int? Adults { get; set; }
    public int? Children { get; set; }
    public bool Hidden { get; set; }

    // Whether the stay and taxi card is shown (owner and joined member).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutingArrangeDto? Arrange { get; set; }

    // The money of a plan that has ended, as the caller sees it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TripMoneyStateDto? Money { get; set; }
}

public class OutingArrangeDto
{
    public bool Show { get; set; }

    // Owner only: false = too many are going for one taxi request.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanRequestTaxi { get; set; }
}

// state: owe | confirm | owed | settled | none. amount and people only while something is open; name only for one counterpart.
public class TripMoneyStateDto
{
    public string State { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Amount { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? People { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }
    public bool Frozen { get; set; }
    public bool CanAdd { get; set; }
}

// GET /trips/{id}. point = the city centre (plan), the event venue or the ride meeting point. shareUrl: public and friends = /go/o/{tripId};
// private = absent.
public class OutingPageDto : OutingCardDto
{
    public string About { get; set; } = string.Empty;
    public GeoPointDto Point { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutingPlaceLineDto? Place { get; set; }
    public OutingViewerDto Viewer { get; set; } = new();
    public IReadOnlyList<GoingFaceDto> GoingPreview { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShareUrl { get; set; }
    public int Version { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutingMemberBlockDto? Member { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutingMeetDto? Meet { get; set; }
}

// ---------------------------------------------------------------------------------------------------------------- places

public class OutingPlaceItemDto
{
    public string SpotId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? ImageUrl { get; set; }
    public int? Day { get; set; }
}

// GET /trips/{id}/places.
public class OutingPlacesDto
{
    public int Version { get; set; }
    public IReadOnlyList<OutingPlaceItemDto> Items { get; set; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PlaceRefItemRequest
{
    public string? SpotId { get; set; }
    public int? Day { get; set; }
}

// PUT /trips/{id}/places (owner only, max 60; day 1..6 and inside the exact date range; the server snapshots names and points).
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PutPlacesRequest
{
    public int Version { get; set; }
    public List<PlaceRefItemRequest> Places { get; set; } = [];
}

// ------------------------------------------------------------------------------------------------------ limits and locks

// data of PlanLimitReached / EventLimitReached / RideLimitReached. used = OPEN items; the refusal rule is used >= limit.
public class LimitData
{
    public string Kind { get; set; } = string.Empty;
    public int Limit { get; set; }
    public int Used { get; set; }
    public int Locked { get; set; }
    public int FreeLimit { get; set; }
    public int PaidLimit { get; set; }
    public bool CanUpgrade { get; set; }
    public string PlanState { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? EndsAt { get; set; }
}

public class LockedItemDto
{
    public Guid TripId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public OutingWhenDto When { get; set; } = new();
    public int GoingCount { get; set; }
    public DateTime LockedAt { get; set; }
    public string LockReason { get; set; } = string.Empty;
}

// GET /trips/locked (cap 50).
public class LockedItemsDto
{
    public IReadOnlyList<LockedItemDto> Items { get; set; } = [];
    public int FreePlans { get; set; }
    public int FreeEvents { get; set; }
    public int FreeRides { get; set; }
}

// --------------------------------------------------------------------------------------------------------- join, members

// POST /trips/{id}/join-requests. note is null from the one-tap CTA.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class JoinRequestBody
{
    public Guid ClientRequestId { get; set; }
    public string? Note { get; set; }
}

// 202 {state:"requested", requestId, tripId} on a public outing; 200 {state:"joined", tripId} for a friend of the owner
// on a friends outing, and for a link redeem.
public class JoinResultDto
{
    public string State { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestId { get; set; }
    public Guid TripId { get; set; }
}

public class JoinRequestRowDto
{
    public Guid RequestId { get; set; }
    public PersonLiteDto Person { get; set; } = new();
    public bool IsFriend { get; set; }
    public bool ViaLink { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

// A co-member in a block with the viewer: name "Traveller", no userId, no photoUrl.
public class MemberRowDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PhotoUrl { get; set; }
    public string Initial { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string JoinedVia { get; set; } = string.Empty;
    public FriendStateDto Friend { get; set; } = new();
    public int? Age { get; set; }
    public string? HomeCity { get; set; }
    // The blue tick beside the name (Users.FaceStatus = Verified); false for a blocked "Traveller" row.
    public bool Verified { get; set; }
}

public class BannedMemberDto
{
    public PersonLiteDto Person { get; set; } = new();
    public DateTime RemovedAt { get; set; }
}

// --------------------------------------------------------------------------------------------------------------- invites

// state: none | invited | member | requested | cannot.
public class InviteCandidateDto
{
    public PersonLiteDto Person { get; set; } = new();
    public string State { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }
}

public class InviteDto
{
    public Guid MemberId { get; set; }
    public OutingCardDto Outing { get; set; } = new();
    public PersonLiteDto InvitedBy { get; set; } = new();
    public DateTime CreatedAt { get; set; }
}

// url = https://developerbymistake.tech/go/p#<code>: the code travels only in the fragment and in POST bodies.
public class InviteLinkDto
{
    public string Url { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public int UsesLeft { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class InvitePreviewRequest
{
    public string? Code { get; set; }
}

// redeemMode: "join" | "request" (a gender-limited outing never joins directly from a link). about = the Details text of the
// outing (frame V3), only in a served preview; every refusal stays the one 404.
public class InvitePreviewDto
{
    public OutingCardDto Outing { get; set; } = new();
    public bool CanRedeem { get; set; }
    public string RedeemMode { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }
    public string About { get; set; } = string.Empty;
}

// POST /trips/invite-links/redeem -> 200 {state:"joined", tripId} | 202 {state:"requested", tripId}.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class RedeemInviteRequest
{
    public string? Code { get; set; }
    public Guid ClientRequestId { get; set; }
}

// ------------------------------------------------------------------------------------------------- inbox, notices, chat

// GET /requests/inbox. kind: friend | join | invite. id = the request id (friend, join) or the member id (invite).
public class RequestInboxRowDto
{
    public string Kind { get; set; } = string.Empty;
    public Guid Id { get; set; }
    public PersonLiteDto Person { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TripId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TripTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TripKind { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

// GET /notices?tab=all|requests|plans. tripTitle is null when the caller can no longer see the outing.
public class NoticeRowDto
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = string.Empty;
    public PersonLiteDto? Actor { get; set; }
    public Guid? TripId { get; set; }
    public string? TripTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TripKind { get; set; }
    // FriendPosted only: the spot, else the city; null when the caller can no longer see the outing.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaceName { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool Read { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Count { get; set; }
}

// PUT /social/chat/rooms/{id}/mute.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class ChatMuteRequest
{
    public bool Muted { get; set; }
}

// Hub event PlanChanged: ids only. tripId null for the user scopes (limits, friends, friendRequests).
public class PlanChangedDto
{
    public Guid? TripId { get; set; }
    public string Scope { get; set; } = string.Empty;
}

// -------------------------------------------------------------------------------------------------------------- feedback

// POST /social/feedback -> 200 {}. text 10..2000; at most 5 per 24 h.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class FeedbackRequest
{
    public string? Text { get; set; }
    public Guid ClientRequestId { get; set; }
}

// Admin GET /admin/feedback?cursor -> {items, nextCursor}.
public class AdminFeedbackRowDto
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? AppVersion { get; set; }
    public DateTime CreatedAt { get; set; }
}
