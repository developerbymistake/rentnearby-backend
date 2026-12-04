using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Social.Chat;

// Needs RENTNEARBY_TEST_DB; skipped without it. chatsOnly leaves out exactly the rows the list shows as enquiry-only.
public class ChatRowsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly string[] Types = ["text", "quick_reply"];

    [IntegrationFact]
    public async Task Enquiry_only_rows_are_left_out_so_a_page_never_hides_older_chats()
    {
        await using var ctx = CreateContext();
        var owner = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var hidden = new List<Guid>();
        var shown = new List<Guid>();
        // The newest 25 hold only an enquiry card; the 45 older ones are chats (every third with an enquiry and a message).
        for (var i = 0; i < 70; i++)
        {
            var traveller = Guid.NewGuid();
            var conversation = new Conversation
            {
                Id = Guid.NewGuid(), RenterId = traveller, OwnerId = owner, ListingType = ListingKinds.Stay, ListingId = Guid.NewGuid(),
                CreatedAt = now, LastMessageAt = now.AddMinutes(-i),
            };
            ctx.Conversations.Add(conversation);
            var enquiry = i < 25 || i % 3 == 0;
            if (enquiry)
                ctx.TripEnquiries.Add(new TripEnquiry
                {
                    Id = Guid.NewGuid(), TravellerUserId = traveller, OwnerUserId = owner, Kind = TripEnquiryKinds.Stay,
                    ListingId = conversation.ListingId, ListingName = "Stay", Status = TripEnquiryStatuses.Asked,
                    ConversationId = conversation.Id, ExpiresAt = now.AddDays(1), CreatedAt = now, UpdatedAt = now,
                });
            if (i >= 25)
                ctx.Messages.Add(new Message
                {
                    Id = Guid.NewGuid(), ConversationId = conversation.Id, SenderId = traveller, Type = "text", CreatedAt = now,
                });
            (i < 25 ? hidden : shown).Add(conversation.Id);
        }
        await ctx.SaveChangesAsync();

        var rows = ConversationRepository.ChatRows(ctx, owner, callerIsSeeker: false, Types);
        var first = await ConversationRepository.SeekPageAsync(rows, null, null, 21);
        var second = await ConversationRepository.SeekPageAsync(rows, first[19].LastMessageAt, first[19].Id, 21);
        var third = await ConversationRepository.SeekPageAsync(rows, second[19].LastMessageAt, second[19].Id, 21);

        Assert.Equal(shown, first.Take(20).Concat(second.Take(20)).Concat(third).Select(c => c.Id));
        Assert.Equal(70, await ctx.Conversations.CountAsync(c => c.OwnerId == owner));

        // A guest who is not a seeker does not see his own enquiry card, so his row stays a normal row.
        var guest = await ctx.Conversations.Where(c => c.Id == hidden[0]).Select(c => c.RenterId).SingleAsync();
        Assert.Single(await ConversationRepository.ChatRows(ctx, guest, callerIsSeeker: false, Types).ToListAsync());
        Assert.Empty(await ConversationRepository.ChatRows(ctx, guest, callerIsSeeker: true, Types).ToListAsync());
    }
}
