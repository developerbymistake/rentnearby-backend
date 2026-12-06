using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Interfaces;

public interface IConversationRepository : IRepository<Conversation>
{
    Task<Conversation?> FindExistingAsync(Guid renterId, Guid ownerId, string listingType, Guid listingId);

    // Blocking is between two people, not scoped to one listing — this finds every
    // conversation between the pair (in either renter/owner direction) so a block
    // can be applied everywhere at once.
    Task<IReadOnlyList<Conversation>> GetAllBetweenUsersAsync(Guid userA, Guid userB);

    // Atomic bump of the recipient's unread counter + last-message preview together, in one
    // ExecuteUpdateAsync — replaces the old tracked-entity mutation that let concurrent writers
    // to the same Conversation row (message send, mark-read, block/unblock) clobber each
    // other's changes on every field, not just the counter. Returns the recipient's fresh
    // unread count for the caller to broadcast.
    Task<int> ApplyIncomingMessageAsync(Guid conversationId, DateTime lastMessageAt, string lastMessagePreview, bool recipientIsRenter);
}
