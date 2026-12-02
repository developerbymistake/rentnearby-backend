using RentNearBy.Core.Models.Friends;

namespace RentNearBy.Core.Entities.Friends;

// Table "FriendRequests". The stored word of an open request is Pending.
public class FriendRequest
{
    public Guid Id { get; set; }
    public Guid FromUserId { get; set; }
    public Guid ToUserId { get; set; }
    public Guid PairLowId { get; set; }
    public Guid PairHighId { get; set; }
    public string Status { get; set; } = FriendRequestStatuses.Pending;
    public string Source { get; set; } = FriendRequestSources.Search;
    public Guid ClientRequestId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RespondedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public bool BlockedSender { get; set; }
}
