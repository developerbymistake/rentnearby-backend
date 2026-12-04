using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Social.Chat;

// Needs RENTNEARBY_TEST_DB; skipped without it. Sparse unread rows come in full pages, never an empty page with more behind it.
public class ChatListFilterIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Unread_pages_hold_only_unread_chats_twenty_at_a_time()
    {
        await using var ctx = CreateContext();
        var owner = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var unread = new List<Guid>();
        for (var i = 0; i < 135; i++)
        {
            var conversation = new Conversation
            {
                Id = Guid.NewGuid(), RenterId = Guid.NewGuid(), OwnerId = owner, ListingType = ListingKinds.Stay, ListingId = Guid.NewGuid(),
                CreatedAt = now, LastMessageAt = now.AddMinutes(-i), UnreadCountForOwner = i % 3 == 0 ? 1 : 0,
                // The other side's counter never counts for the owner.
                UnreadCountForRenter = 1,
            };
            ctx.Conversations.Add(conversation);
            if (i % 3 == 0) unread.Add(conversation.Id);
        }
        await ctx.SaveChangesAsync();

        var rows = ConversationRepository.Filtered(ctx.Conversations.Where(c => c.RenterId == owner || c.OwnerId == owner), ctx, owner, true, null);
        var first = await ConversationRepository.SeekPageAsync(rows, null, null, 21);
        var second = await ConversationRepository.SeekPageAsync(rows, first[19].LastMessageAt, first[19].Id, 21);
        var third = await ConversationRepository.SeekPageAsync(rows, second[19].LastMessageAt, second[19].Id, 21);

        Assert.Equal(45, unread.Count);
        Assert.Equal(5, third.Count);
        Assert.Equal(unread, first.Take(20).Concat(second.Take(20)).Concat(third).Select(c => c.Id));
        Assert.Empty(await ConversationRepository.Filtered(rows, ctx, owner, false, "nobody by this name").ToListAsync());
    }
}
