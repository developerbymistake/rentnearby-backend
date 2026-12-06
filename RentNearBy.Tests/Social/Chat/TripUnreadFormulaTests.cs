using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

// The trip unread formula, the self-read event and the messages page contract, read from the statements (no database).
public class TripUnreadFormulaTests
{
    private static string Unread()
        => (string)typeof(SocialChatService).GetProperty("UnreadOf", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static string Field(string name)
        => (string)typeof(SocialChatService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void A_system_line_never_counts()
        => Assert.Contains("ux.\"SystemKind\" IS NULL", Unread());

    [Fact]
    public void An_expired_message_never_counts_whether_or_not_the_purge_ran()
    {
        Assert.Contains("ux.\"ExpiresAt\" > now()", Unread());
        Assert.DoesNotContain("\"LastSeq\" - GREATEST", Unread());
    }

    [Fact]
    public void A_blocked_sender_and_the_members_own_message_never_count()
    {
        Assert.Contains("ux.\"SenderId\" <> mu.\"UserId\"", Unread());
        Assert.Contains("\"UserBlocks\"", Unread());
    }

    [Fact]
    public void The_joiners_own_join_line_is_zero_because_the_count_starts_after_join_clear_read_and_first_live()
    {
        foreach (var column in new[] { "mu.\"LastReadSeq\"", "mu.\"JoinedSeq\"", "mu.\"ClearedUpToSeq\"", "r.\"FirstLiveSeq\" - 1" })
            Assert.Contains(column, Unread());
    }

    [Fact]
    public void The_count_is_capped_at_100_through_a_limit_subquery()
    {
        Assert.Equal(100, SocialChatService.TripUnreadCap);
        Assert.Contains("LIMIT 100) uq", Unread());
    }

    [Fact]
    public void The_sync_heads_count_with_the_same_message_formula_and_not_the_old_seq_difference()
    {
        var heads = SocialChatSync.SqlFor(true);
        Assert.Contains("LIMIT 100) uq", heads);
        Assert.Contains("ux.\"SystemKind\" IS NULL", heads);
        Assert.DoesNotContain("\"LastSeq\" - GREATEST", heads.Replace("r.\"LastSeq\" AS", ""));
    }

    [Fact]
    public void The_per_message_block_probe_runs_only_for_a_member_with_a_block_row()
    {
        var sql = Unread();
        var guard = sql.IndexOf("CASE WHEN EXISTS (SELECT 1 FROM \"UserBlocks\" ua WHERE ua.\"BlockerId\" = mu.\"UserId\")", StringComparison.Ordinal);
        var probe = sql.IndexOf("ub.\"BlockerId\" = mu.\"UserId\"", StringComparison.Ordinal);
        Assert.True(guard >= 0 && probe > guard);
        Assert.Contains("ELSE TRUE END", sql);
    }

    [Fact]
    public void The_badge_page_and_list_use_one_formula_with_the_pages_visibility_rules()
    {
        Assert.Contains(Unread().Replace("mu.", "mm."), SocialChatService.RoomSelect);
        Assert.Contains("m.\"ExpiresAt\" > now()", Field("MessagesSql"));
        Assert.Contains("m.\"Seq\" > mm.\"ClearedUpToSeq\"", Field("MessagesSql"));
        Assert.Contains("m.\"Seq\" > mm.\"JoinedSeq\"", Field("MessagesSql"));
    }

    [Fact]
    public void The_list_preview_is_hidden_when_the_last_message_is_past_its_life()
    {
        Assert.Contains("lp.\"Seq\" = r.\"LastSeq\" AND lp.\"ExpiresAt\" > now()", SocialChatService.RoomSelect);
        Assert.Contains("AS \"LastPreview\"", SocialChatService.RoomSelect);
    }

    [Fact]
    public void The_group_floor_is_per_recipient_and_leaves_blocked_members_out()
    {
        var floor = Field("TripReadFloorSql");
        Assert.Contains("\"UserBlocks\"", floor);
        Assert.Contains("x.\"UserId\" <> @me", floor);
        Assert.Contains("\"UserBlocks\"", Field("RoomHeadSql"));
    }

    [Fact]
    public void Self_read_goes_to_the_reader_group_only_with_room_seq_and_unread()
    {
        var reader = Guid.NewGuid();
        var room = Guid.NewGuid();
        var e = SocialChatService.SelfReadEvent(reader, room, 7, 3);
        Assert.Equal(SocialHubEventNames.DmSelfRead, e.Event);
        Assert.Equal(reader, e.UserId);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(e.Payload));
        Assert.Equal(room, doc.RootElement.GetProperty("roomId").GetGuid());
        Assert.Equal(7, doc.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(3, doc.RootElement.GetProperty("unread").GetInt32());
    }

    [Fact]
    public void Trip_read_events_skip_the_reader_and_floors_that_did_not_move()
    {
        var reader = Guid.NewGuid();
        var moved = Guid.NewGuid();
        var same = Guid.NewGuid();
        var events = SocialChatService.TripReadEvents(reader, Guid.NewGuid(), 5,
            [(reader, 9L), (moved, 9L), (same, 5L)]);
        var told = Assert.Single(events);
        Assert.Equal(moved, told.UserId);
        Assert.Equal(SocialHubEventNames.DmRead, told.Event);
    }

    [Fact]
    public void The_messages_page_carries_hasMore_firstLiveSeq_lastSeq_and_serverNow()
    {
        var head = Field("RoomHeadSql");
        Assert.Contains("now() AS \"ServerNow\"", head);
        Assert.Contains("AS \"FirstLiveSeq\"", head);
        var json = JsonSerializer.Serialize(new RentNearBy.Core.DTOs.Social.ChatMessagesPageDto { HasMore = false, LastSeq = 4, FirstLiveSeq = 1, ServerNow = DateTime.UtcNow },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var key in new[] { "\"hasMore\":false", "\"lastSeq\":4", "\"firstLiveSeq\":1", "\"serverNow\":" }) Assert.Contains(key, json);
    }
}

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. Not run locally.
public class TripUnreadFormulaIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, true), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    [IntegrationFact]
    public async Task The_badge_equals_the_messages_the_page_lists_and_the_join_line_is_not_unread()
    {
        Guid owner, member, trip, invite;
        await using (var ctx = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(ctx, 2);
            (owner, member) = (p[0], p[1]);
            trip = await BuddySeed.TripAsync(ctx, owner);
            invite = (await BuddySeed.MembersAsync(ctx, trip, owner, [member], TripMemberStatuses.Invited))[0];
            foreach (var u in p) await SocialSeed.ProfileAsync(ctx, u); // batch-loop: two people
        }
        await using (var ctx = CreateContext()) Assert.True((await new RentNearBy.Tests.Outings.Join.OutingJoinKit(ctx).Invites.AcceptAsync(invite, member)).Ok);
        Guid room;
        await using (var ctx = CreateContext()) room = (await ctx.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.TripId == trip && r.Kind == ChatKinds.Trip)).Id;
        for (var i = 0; i < 2; i++)
        {
            await using var ctx = CreateContext(); // batch-loop: two sends
            Assert.True((await Chat(ctx).SendAsync(owner, room, Guid.NewGuid(), "Meet at 6")).Ok);
        }

        await using var read = CreateContext();
        var unread = (await SocialChatService.UnreadAsync(read, member)).Trips;
        var page = (await Chat(read).MessagesAsync(member, room, null, null, null)).Value!;
        Assert.Equal(page.Items.Count(m => m.System is null && m.SenderId != member), unread);
        Assert.Equal(2, unread);
    }
}
