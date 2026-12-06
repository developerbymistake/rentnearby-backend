using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class ConversationRepository : Repository<Conversation>, IConversationRepository
{
    public ConversationRepository(ApplicationDbContext context) : base(context) { }

    public async Task<Conversation?> FindExistingAsync(Guid renterId, Guid ownerId, string listingType, Guid listingId)
        => await _context.Conversations
            .FirstOrDefaultAsync(c =>
                c.RenterId == renterId && c.OwnerId == ownerId &&
                c.ListingType == listingType && c.ListingId == listingId);

    public async Task<IReadOnlyList<Conversation>> GetAllBetweenUsersAsync(Guid userA, Guid userB)
        => await _context.Conversations
            .Where(c =>
                (c.RenterId == userA && c.OwnerId == userB) ||
                (c.RenterId == userB && c.OwnerId == userA))
            .ToListAsync();

    // LastMessageAt/preview only move forward: every SET reads the row's old values, so an older message that
    // commits last keeps the newer preview (the unread bump is unconditional).
    public async Task<int> ApplyIncomingMessageAsync(Guid conversationId, DateTime lastMessageAt, string lastMessagePreview, bool recipientIsRenter)
    {
        if (recipientIsRenter)
        {
            await _context.Conversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LastMessageAt, c => c.LastMessageAt > lastMessageAt ? c.LastMessageAt : lastMessageAt)
                .SetProperty(c => c.LastMessagePreview, c => c.LastMessageAt > lastMessageAt ? c.LastMessagePreview : lastMessagePreview)
                .SetProperty(c => c.UnreadCountForRenter, c => c.UnreadCountForRenter + 1));
        }
        else
        {
            await _context.Conversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LastMessageAt, c => c.LastMessageAt > lastMessageAt ? c.LastMessageAt : lastMessageAt)
                .SetProperty(c => c.LastMessagePreview, c => c.LastMessageAt > lastMessageAt ? c.LastMessagePreview : lastMessagePreview)
                .SetProperty(c => c.UnreadCountForOwner, c => c.UnreadCountForOwner + 1));
        }

        return await _context.Conversations.Where(c => c.Id == conversationId)
            .Select(c => recipientIsRenter ? c.UnreadCountForRenter : c.UnreadCountForOwner)
            .FirstAsync();
    }
}
