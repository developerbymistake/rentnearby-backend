namespace RentNearBy.Core.DTOs.Buddy;

// Lane BE2 (contract 2.2). Every field here is on the allow list; nothing else is ever serialised for a viewer.

public sealed record SharingResult<T>(T? Value, string? ErrorType = null, object? ErrorData = null, int? Status = null)
{
    public bool Ok => ErrorType is null;

    public static SharingResult<T> Success(T value) => new(value);

    public static SharingResult<T> Fail(string type, object? data = null, int? status = null) => new(default, type, data, status);
}

public class TripInviteRequest
{
    public List<Guid> UserIds { get; set; } = [];
    public Guid ClientRequestId { get; set; }
}

public class TripMembersDto
{
    public Guid TripId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public int TravellerCount { get; set; }
    public int MaxTravellers { get; set; }
    public int PendingInvites { get; set; }
    public int SeatsLeft { get; set; }
    public List<TripJoinedPersonDto> Joined { get; set; } = [];
    public List<TripInvitedPersonDto> Invited { get; set; } = [];
    public bool CanInvite { get; set; }
    public bool CanLeave { get; set; }
}

public class TripJoinedPersonDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string? Username { get; set; }
    public string Initial { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public bool IsMe { get; set; }
    public DateTime? JoinedAt { get; set; }
}

public class TripInvitedPersonDto
{
    public Guid MemberId { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string? Username { get; set; }
    public string Initial { get; set; } = string.Empty;
    public DateTime InvitedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class TripInviteResultDto
{
    public List<TripInviteOutcomeDto> Results { get; set; } = [];
    public int SeatsLeft { get; set; }
}

public class TripInviteOutcomeDto
{
    public Guid UserId { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public Guid? MemberId { get; set; }
}

public class TripStatusDto
{
    public string Status { get; set; } = string.Empty;
}

public class TripJoinedDto
{
    public Guid TripId { get; set; }
    public string Status { get; set; } = string.Empty;
}

public class TripRemovedDto
{
    public string Status { get; set; } = string.Empty;
    public int SharesExpenses { get; set; }
}

public class TripLeftDto
{
    public string Status { get; set; } = string.Empty;
    public bool HasShare { get; set; }
}

public class TripCountDto
{
    public int Count { get; set; }
}

public class TripOwnerRefDto
{
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string? Username { get; set; }
}

public class TripInvitePreviewDto
{
    public Guid MemberId { get; set; }
    public Guid? TripId { get; set; }
    public TripOwnerRefDto Owner { get; set; } = new();
    public string Title { get; set; } = string.Empty;
    public List<string> LegCities { get; set; } = [];
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int DayCount { get; set; }
    public int CityCount { get; set; }
    public int TravellerCount { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool AlreadyMember { get; set; }
}

// data of 404 InviteEnded. Reason: Cancelled | Expired | Declined | Unknown.
public class InviteEndedDataDto
{
    public string Reason { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? OwnerName { get; set; }
}

// data of 403 NotOnTrip (S14, former traveller).
public class NotOnTripDataDto
{
    public bool HasShare { get; set; }
    public string Title { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? EndedHow { get; set; }
}

// State: NotAdded | Arranging | Booked | Completed.
public class TripViewerTaxiDto
{
    public string State { get; set; } = "NotAdded";
    public string? VehicleType { get; set; }
    public string? DriverFirstName { get; set; }
    public DateOnly? PickupDate { get; set; }
    public string? PickupTime { get; set; }
}

public class TripSharedListDto
{
    public List<TripSharedItemDto> Items { get; set; } = [];
    public List<TripInviteCardDto> Invites { get; set; } = [];
    public List<TripFormerCardDto> Former { get; set; } = [];
    public string? NextCursor { get; set; }
    public TripSharedCountsDto Counts { get; set; } = new();
}

public class TripSharedItemDto
{
    public Guid TripId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Role { get; set; } = "Viewer";
    public string OwnerName { get; set; } = string.Empty;
    public List<string> LegCities { get; set; } = [];
    public int DayCount { get; set; }
    public int SpotCount { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int TravellerCount { get; set; }
    public int ProgressPercent { get; set; }
    public string StayState { get; set; } = string.Empty;
    public string TaxiState { get; set; } = string.Empty;
    public string PlanState { get; set; } = "Saved";
    public DateTime? JoinedAt { get; set; }
    public TripSharedMoneyDto Expenses { get; set; } = new();
    // Trip compaction: always present; LegCities then come from the kept summary.
    public bool Archived { get; set; }
    // My Trips Joined card: joined members (owner not counted, the caller included) and the first three of them.
    public int JoinedCount { get; set; }
    public List<TravellerChipDto> JoinedPeople { get; set; } = [];
}

public class TripSharedMoneyDto
{
    public bool HasExpenses { get; set; }
    public long Spent { get; set; }
    public int MyShare { get; set; }
    public int OpenPayments { get; set; }
    public bool Settled { get; set; } = true;
}

public class TripInviteCardDto
{
    public Guid MemberId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int DayCount { get; set; }
    public int CityCount { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class TripFormerCardDto
{
    public Guid TripId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string EndedHow { get; set; } = string.Empty;
    public int MyNet { get; set; }
    public string? OwesToName { get; set; }
    public int SharedCount { get; set; }
}

public class TripSharedCountsDto
{
    public int Upcoming { get; set; }
    public int Past { get; set; }
}

// Option: Available | OnTrip | InviteSent | Full | NoPlaces.
public class TripInviteOptionDto
{
    public Guid TripId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int DayCount { get; set; }
    public int TravellerCount { get; set; }
    public string Option { get; set; } = string.Empty;
}
