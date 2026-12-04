using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class ConversationRepository : Repository<Conversation>, IConversationRepository
{
    public ConversationRepository(ApplicationDbContext context) : base(context) { }

    // The chats the new app lists: the caller's conversations minus the enquiry-only ones (a Stay conversation whose trip
    // enquiry card the caller sees and that holds no message a person wrote). The same rule as the chat list's tripEnquiry +
    // hasChat flags (TripEnquiryAuth.VisibleTo: a guest who is not a seeker does not see his own card, so his row stays),
    // and the one predicate of the chat-only unread total.
    public static IQueryable<Conversation> ChatRows(
        ApplicationDbContext db, Guid userId, bool callerIsSeeker, string[] realTypes)
        => db.Conversations.Where(c => (c.RenterId == userId || c.OwnerId == userId)
            && !(c.ListingType == ListingKinds.Stay
                && db.TripEnquiries.Any(e => e.ConversationId == c.Id && (callerIsSeeker || e.TravellerUserId != userId))
                && !db.Messages.Any(m => m.ConversationId == c.Id && realTypes.Contains(m.Type))));

    // The Chats list's Unread chip and name search, over the caller's own rows: other person, stay name, city (else district).
    public static IQueryable<Conversation> Filtered(
        IQueryable<Conversation> rows, ApplicationDbContext db, Guid userId, bool unread, string? q)
    {
        if (unread) rows = rows.Where(c => (c.RenterId == userId && c.UnreadCountForRenter > 0) || (c.OwnerId == userId && c.UnreadCountForOwner > 0));
        if (ListSearch.Pattern(q) is { } like)
            rows = rows.Where(c =>
                db.Users.Any(u => u.Id == (c.RenterId == userId ? c.OwnerId : c.RenterId) && EF.Functions.ILike(u.Name!, like, "\\"))
                || (c.ListingType == ListingKinds.Stay && db.StayListings.Any(s => s.Id == c.ListingId
                    && (EF.Functions.ILike(s.Name!, like, "\\")
                        || (s.City != null && EF.Functions.ILike(s.City.Name, like, "\\"))
                        || (s.City == null && s.District != null && EF.Functions.ILike(s.District.Name, like, "\\"))))));
        return rows;
    }

    public Task<IReadOnlyList<Conversation>> GetForUserPagedAsync(Guid userId, int offset, int limit)
        => OffsetPageAsync(_context.Conversations.Where(c => c.RenterId == userId || c.OwnerId == userId), offset, limit);

    public static async Task<IReadOnlyList<Conversation>> OffsetPageAsync(IQueryable<Conversation> rows, int offset, int limit)
        => await rows
            .OrderByDescending(c => c.LastMessageAt)
            .ThenByDescending(c => c.Id)
            .Skip(offset)
            .Take(limit)
            .AsNoTracking()
            .ToListAsync();

    // Seek page on (LastMessageAt DESC, Id DESC): rows strictly after the cursor, so a chat that moves to the
    // top between pages is never repeated or skipped on an older page.
    public Task<IReadOnlyList<Conversation>> GetForUserAfterCursorAsync(Guid userId, DateTime? afterAt, Guid? afterId, int limit)
        => SeekPageAsync(_context.Conversations.Where(c => c.RenterId == userId || c.OwnerId == userId), afterAt, afterId, limit);

    public static async Task<IReadOnlyList<Conversation>> SeekPageAsync(
        IQueryable<Conversation> query, DateTime? afterAt, Guid? afterId, int limit)
    {
        if (afterAt is { } at && afterId is { } id)
            query = query.Where(c => c.LastMessageAt <= at && (c.LastMessageAt < at || c.Id.CompareTo(id) < 0));
        return await query
            .OrderByDescending(c => c.LastMessageAt)
            .ThenByDescending(c => c.Id)
            .Take(limit)
            .AsNoTracking()
            .ToListAsync();
    }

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

    public async Task<int> RecomputeUnreadCountAsync(Guid conversationId, Guid readerId, bool readerIsRenter)
    {
        if (readerIsRenter)
        {
            await _context.Conversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(s => s.SetProperty(
                c => c.UnreadCountForRenter,
                c => _context.Messages.Count(m => m.ConversationId == conversationId && m.SenderId != readerId && m.ReadAt == null)));
        }
        else
        {
            await _context.Conversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(s => s.SetProperty(
                c => c.UnreadCountForOwner,
                c => _context.Messages.Count(m => m.ConversationId == conversationId && m.SenderId != readerId && m.ReadAt == null)));
        }

        return await _context.Conversations.Where(c => c.Id == conversationId)
            .Select(c => readerIsRenter ? c.UnreadCountForRenter : c.UnreadCountForOwner)
            .FirstAsync();
    }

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

    public async Task<int> GetTotalUnreadForUserAsync(Guid userId)
        => await _context.Conversations
            .Where(c => c.RenterId == userId || c.OwnerId == userId)
            .SumAsync(c => c.RenterId == userId ? c.UnreadCountForRenter : c.UnreadCountForOwner);
}
