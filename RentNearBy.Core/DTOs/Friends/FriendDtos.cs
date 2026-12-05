using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.DTOs.Friends;

// Wire DTOs of the friend routes (/friends/*), renamed from the buddy DTOs. The block, report and hold DTOs at the end of the
// file are unchanged in shape. Never a phone or a birth date: age in whole years only.

// The pair as the caller sees it. state: none | requested | received | friends | cooldown | self.
// requestId: the open request (requested = mine, received = theirs). availableAt: when a new request may be sent (cooldown).
public class FriendStateDto
{
    public string State { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AvailableAt { get; set; }
    // Seconds from the server's now to availableAt.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryAfterSeconds { get; set; }
}

// GET /friends/quota. max = the plan key SeekerFriendRequestsPerDay; used = requests sent in the rolling 24 h;
// availableAt = when the next one may be sent (null = now); waitingFreesAt = when the oldest waiting request ends.
public class FriendQuotaDto
{
    public int Used { get; set; }
    public int Max { get; set; }
    public DateTime? AvailableAt { get; set; }
    public int Waiting { get; set; }
    public int WaitingMax { get; set; }
    public DateTime? WaitingFreesAt { get; set; }
    public bool CanUpgrade { get; set; }
    public DateTime? HeldUntil { get; set; }
    public DateTime ServerNow { get; set; }
}

// GET /friends.
public class FriendItemDto
{
    public PersonLiteDto Person { get; set; } = new();
    public DateTime Since { get; set; }
}

// GET /friends/requests?box=received.
public class ReceivedFriendRequestDto
{
    public Guid RequestId { get; set; }
    public PersonLiteDto Person { get; set; } = new();
    public DateTime CreatedAt { get; set; }
}

// GET /friends/requests?box=sent. state: waiting | ended.
public class SentFriendRequestDto
{
    public Guid RequestId { get; set; }
    public PersonLiteDto Person { get; set; } = new();
    public string State { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool CanCancel { get; set; }
}

// POST /friends/requests. source: search | qr | profile | plan.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SendFriendRequestBody
{
    public Guid ToUserId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string? Source { get; set; }
}

// 201: a new request (state "pending"). 200: the same open request again.
public class FriendRequestCreatedDto
{
    public Guid RequestId { get; set; }
    public string State { get; set; } = "pending";
    public DateTime ExpiresAt { get; set; }
}

// 200 on a crossing send (the other side had already asked): the two are friends now.
public class FriendRequestAcceptedDto
{
    public string State { get; set; } = "accepted";
    public PersonLiteDto Friend { get; set; } = new();
}

// POST /friends/requests/{id}/accept.
public class FriendAcceptDto
{
    public PersonLiteDto Friend { get; set; } = new();
}

// POST /friends/find: a username or a QR payload.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class FindFriendRequest
{
    public string? Query { get; set; }
    public string? Source { get; set; }
}

public class FoundPersonDto
{
    public PersonLiteDto Person { get; set; } = new();
    public FriendStateDto Friend { get; set; } = new();
}

public class FindFriendResponse
{
    public bool Found { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FoundPersonDto? Person { get; set; }
}

public class CountedPageDto<T>
{
    public IReadOnlyList<T> Items { get; set; } = [];
    public int Count { get; set; }
    public string? NextCursor { get; set; }
}

// ------------------------------------------------------------------------------------------- block, report, hold (kept)

public class AlsoReportDto
{
    public Guid ReasonId { get; set; }
    public string? Note { get; set; }
}

public class BlockPersonRequest
{
    public AlsoReportDto? AlsoReport { get; set; }
    public string? Context { get; set; }
}

// username is always null here: it goes only to friends, and a blocked person is never a friend.
public class BlockedPersonDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string? Username { get; set; }
    public string Initial { get; set; } = string.Empty;
    public DateTime BlockedAt { get; set; }
}

public class ReportPersonRequest
{
    public Guid ReasonId { get; set; }
    public string? Note { get; set; }
    public bool AlsoBlock { get; set; }
    public string? Context { get; set; }
}

public class UserReportReasonDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public class TripInCommonDto
{
    public Guid TripId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string MyRole { get; set; } = string.Empty;
}

public class BlockContextDto
{
    public PersonDto? Person { get; set; }
    public List<TripInCommonDto> TripsInCommon { get; set; } = [];
}

// PUT /admin/users/{id}/social-hold. until null clears the hold; a reason is always required (audit row).
public class SocialHoldRequest
{
    public DateTime? Until { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class SocialHoldDto
{
    public Guid UserId { get; set; }
    public DateTime? FriendRequestsHeldUntil { get; set; }
}

public class PersonReportCountsDto
{
    public int Reports30d { get; set; }
    public int Reporters30d { get; set; }
    public int BlocksReceived30d { get; set; }
    public int RequestsSent7d { get; set; }
    public int RequestsAccepted7d { get; set; }
}
