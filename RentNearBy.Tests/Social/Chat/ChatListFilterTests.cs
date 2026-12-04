using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

// The Unread chip, the Friends chip and the name search of the three chat sources, read from the SQL (no database).
public class ChatListFilterTests
{
    private static string Conversations(bool unread, string? q)
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite())
            .Options);
        var me = Guid.NewGuid();
        return ConversationRepository.Filtered(db.Conversations.Where(c => c.RenterId == me || c.OwnerId == me), db, me, unread, q).ToQueryString();
    }

    [Fact]
    public void The_search_pattern_is_a_contains_match_with_typed_wildcards_escaped()
    {
        Assert.Null(ListSearch.Pattern(null));
        Assert.Null(ListSearch.Pattern("   "));
        Assert.Equal("%meera%", ListSearch.Pattern("  meera "));
        Assert.Equal(@"%50\%\_a\\b%", ListSearch.Pattern(@"50%_a\b"));
        Assert.Equal(ListSearch.MaxLength + 2, ListSearch.Pattern(new string('a', 500))!.Length);
    }

    [Fact]
    public void Stay_conversations_filter_the_callers_own_unread_counter()
    {
        var sql = Conversations(unread: true, q: null);
        Assert.Contains("\"UnreadCountForRenter\" > 0", sql);
        Assert.Contains("\"UnreadCountForOwner\" > 0", sql);
        Assert.DoesNotContain("ILIKE", sql);
    }

    [Fact]
    public void Stay_conversations_search_the_other_person_the_stay_name_and_the_place()
    {
        var sql = Conversations(unread: false, q: "deodar");
        Assert.Contains("\"Users\"", sql);
        Assert.Contains("\"StayListings\"", sql);
        Assert.Contains("\"Cities\"", sql);
        Assert.Contains("\"Districts\"", sql);
        Assert.Contains("ILIKE", sql);
        Assert.DoesNotContain("\"UnreadCountForRenter\" > 0", sql);
    }

    [Theory]
    [InlineData(ChatBuckets.People)]
    [InlineData(ChatBuckets.Trips)]
    public void Rooms_without_a_filter_add_no_condition(string bucket)
    {
        var sql = SocialChatService.RoomsSql(bucket, after: false);
        Assert.DoesNotContain("ILIKE", sql);
        Assert.DoesNotContain("AND mm.\"LeftAt\" IS NULL AND", sql);
    }

    [Fact]
    public void Unread_rooms_are_filtered_by_the_same_count_the_row_shows_and_never_a_left_room()
    {
        foreach (var bucket in new[] { ChatBuckets.People, ChatBuckets.Trips })
        {
            var sql = SocialChatService.RoomsSql(bucket, after: true, unread: true);
            var where = sql[sql.IndexOf("WHERE mm.\"UserId\" = @me", StringComparison.Ordinal)..];
            Assert.Contains("AND mm.\"LeftAt\" IS NULL AND (CASE WHEN r.\"Kind\"", where);
            Assert.Contains("ELSE mm.\"UnreadCount\" END) > 0", where);
            Assert.DoesNotContain("mu.", where);
            // The filter sits before the keyset and the order, so a page is full of matches.
            Assert.True(where.IndexOf("> 0", StringComparison.Ordinal) < where.LastIndexOf("ORDER BY", StringComparison.Ordinal));
            Assert.Contains("< (@at, @id)", where);
            Assert.EndsWith("LIMIT @take", sql);
        }
    }

    [Fact]
    public void Room_search_matches_the_peer_name_and_for_groups_the_title_of_a_joined_room()
    {
        var people = SocialChatService.RoomsSql(ChatBuckets.People, after: false, search: true);
        Assert.Contains("AND peer.\"Name\" ILIKE @q", people);
        Assert.DoesNotContain("t.\"Title\" ILIKE", people);
        var trips = SocialChatService.RoomsSql(ChatBuckets.Trips, after: false, search: true);
        Assert.Contains("AND mm.\"LeftAt\" IS NULL AND t.\"Title\" ILIKE @q", trips);
        Assert.DoesNotContain("peer.\"Name\" ILIKE", trips);
    }

    [Fact]
    public void The_friends_filter_applies_to_people_rooms_only()
    {
        const string friends = "AND peer.\"Id\" IS NOT NULL AND EXISTS (SELECT 1 FROM";
        Assert.Contains(friends, SocialChatService.RoomsSql(ChatBuckets.People, after: false, friends: true));
        Assert.DoesNotContain(friends, SocialChatService.RoomsSql(ChatBuckets.Trips, after: false, friends: true));
    }
}
