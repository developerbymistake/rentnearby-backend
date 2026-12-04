using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;

namespace RentNearBy.Tests.Social.Chat;

// The predicate of the chat list and of the chat-only unread total, read from the generated SQL (no database).
public class ChatRowsPredicateTests
{
    private static string Sql(bool callerIsSeeker)
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite())
            .Options);
        return ConversationRepository.ChatRows(db, Guid.NewGuid(), callerIsSeeker, ["text"]).ToQueryString();
    }

    [Fact]
    public void Only_a_stay_conversation_can_be_left_out()
        => Assert.Contains($"\"ListingType\" <> '{ListingKinds.Stay}'", Sql(callerIsSeeker: true));

    [Fact]
    public void A_guest_who_is_not_a_seeker_keeps_his_own_enquiry_rows()
    {
        Assert.Contains("\"TravellerUserId\" <>", Sql(callerIsSeeker: false));
        Assert.DoesNotContain("\"TravellerUserId\" <>", Sql(callerIsSeeker: true));
    }
}
