using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using static RentNearBy.Infrastructure.Services.Social.SocialChatSync;
using static RentNearBy.Infrastructure.Services.Social.SocialChatSyncRules;

namespace RentNearBy.Tests.Social.Chat;

// Sync cursor rules, the head mapping and the shared unread fragment (pure, no database).
public class SocialChatSyncRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    [Fact]
    public void No_cursor_reads_as_the_initial_call()
    {
        Assert.Equal(CursorKind.None, Parse(null, Now).Kind);
        Assert.Equal(CursorKind.None, Parse("  ", Now).Kind);
    }

    [Fact]
    public void A_made_cursor_parses_back_to_the_same_instant()
    {
        var at = Now.AddSeconds(-90).AddTicks(1230);
        var p = Parse(MakeCursor(at), Now);
        Assert.Equal(CursorKind.Since, p.Kind);
        Assert.Equal(at.Ticks / 10, p.Since!.Value.Ticks / 10);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("2026-13-45T99:00:00Z")]
    public void A_malformed_cursor_is_invalid(string text) => Assert.Equal(CursorKind.Invalid, Parse(text, Now).Kind);

    [Fact]
    public void An_oversized_cursor_is_invalid() => Assert.Equal(CursorKind.Invalid, Parse(new string('9', 200), Now).Kind);

    [Fact]
    public void A_future_cursor_is_clamped_to_now()
        => Assert.Equal(Now, Parse(MakeCursor(Now.AddDays(3)), Now).Since);

    [Fact]
    public void A_cursor_older_than_the_lookback_reads_as_no_cursor()
        => Assert.Equal(CursorKind.None, Parse(MakeCursor(Now - Lookback - TimeSpan.FromMinutes(1)), Now).Kind);

    [Fact]
    public void The_cursor_trails_the_clock_by_the_overlap_so_a_late_commit_is_still_listed()
    {
        Assert.Equal(Now - Overlap, NextCursor(Now, hasMore: false, lastChangeUtc: Now.AddSeconds(-3)));
        // The overlap must outlast the room lock timeout (1 s) with a wide margin and stay small enough to be cheap.
        Assert.InRange(Overlap.TotalSeconds, 30, 300);
    }

    [Fact]
    public void While_pages_remain_the_cursor_is_the_last_listed_change()
    {
        var last = Now.AddMinutes(-20);
        Assert.Equal(last, NextCursor(Now, hasMore: true, lastChangeUtc: last));
    }

    [Fact]
    public void A_paging_cursor_carries_the_room_id_and_parses_back()
    {
        var room = Guid.NewGuid();
        var p = Parse(MakeCursor(Now.AddMinutes(-5), room), Now);
        Assert.Equal(CursorKind.Since, p.Kind);
        Assert.Equal(room, p.AfterRoom);
        Assert.Null(Parse(MakeCursor(Now.AddMinutes(-5)), Now).AfterRoom);
        Assert.Equal(CursorKind.Invalid, Parse(MakeCursor(Now.AddMinutes(-5)) + "~nope", Now).Kind);
        Assert.Null(Parse(MakeCursor(Now.AddDays(1), room), Now).AfterRoom);
    }

    [Fact]
    public void A_paging_call_resumes_after_the_room_so_equal_change_times_cannot_stall_it()
    {
        var sql = SqlFor(since: true, afterRoom: true);
        Assert.Contains("r.\"Id\") > (@since, @after)", sql);
        Assert.DoesNotContain(">= @since", sql);
    }

    [Fact]
    public void Counts_run_only_on_the_rooms_already_cut_to_the_page()
    {
        var sql = Norm(SqlFor(since: false));
        var pickStart = sql.IndexOf("IN (SELECT", StringComparison.Ordinal);
        var cut = sql.IndexOf("LIMIT @take", StringComparison.Ordinal);
        Assert.True(pickStart >= 0 && cut > pickStart);
        Assert.DoesNotContain("ChatMessages", sql[pickStart..cut]);
        Assert.Contains("ChatMessages", sql[..pickStart]);
        Assert.DoesNotContain("ChatMessages", sql[cut..]);
        var pick = sql[pickStart..cut];
        Assert.Contains(Norm("ORDER BY " + ChangedAt + " DESC, r.\"Id\" DESC"), pick);
        Assert.DoesNotContain("mm.\"SortAt\" DESC", pick);
    }

    [Fact]
    public void Heads_are_capped()
    {
        Assert.Equal(200, MaxHeads);
        Assert.Equal(100, InitialHeads);
        Assert.Contains("LIMIT @take", SqlFor(since: true));
        Assert.Contains("LIMIT @take", SqlFor(since: false));
    }

    [Fact]
    public void A_cursor_call_pages_oldest_first_and_the_initial_call_lists_the_newest()
    {
        Assert.Contains("ASC", SqlFor(since: true));
        Assert.Contains("DESC", SqlFor(since: false));
        Assert.Contains(">= @since", SqlFor(since: true));
        Assert.DoesNotContain("@since", SqlFor(since: false));
    }

    [Fact]
    public void Heads_only_read_rows_of_the_caller()
    {
        foreach (var sql in new[] { SqlFor(true), SqlFor(false) })
        {
            Assert.Contains("mm.\"UserId\" = @me", sql);
            Assert.DoesNotContain("@@filter@@", sql);
        }
        Assert.Contains("\"LeftAt\" IS NOT NULL", MineSql);
    }

    [Fact]
    public void Heads_use_the_shared_unread_fragment_and_the_list_read_only_rule()
    {
        var sql = SqlFor(true);
        Assert.Contains(Norm(SocialUnreadSql.Of("mm", "r")), Norm(sql));
        Assert.Contains(Norm(SocialChatService.TripReadOnlySql), Norm(sql));
    }

    [Fact]
    public void The_unread_fragment_equals_the_one_the_room_list_uses()
    {
        var listSide = typeof(SocialChatService).GetProperty("UnreadOf", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) as string;
        Assert.Equal(Norm(listSide!), Norm(SocialUnreadSql.Of("mu", "r")));
    }

    [Fact]
    public void The_unread_fragment_follows_the_aliases_it_is_given()
    {
        var sql = SocialUnreadSql.Of("mm", "rr");
        Assert.DoesNotContain("mu.", sql);
        Assert.DoesNotContain(" r.", sql);
        Assert.Contains("mm.\"UserId\"", sql);
    }

    private static SyncRow Row(string kind = ChatKinds.Direct, string status = ChatRoomStatuses.Active, DateTime? left = null, int unread = 4) => new()
    {
        RoomId = Guid.NewGuid(), Kind = kind, Status = status, LastSeq = 9, UnreadCount = unread, LeftAt = left,
        LastMessageAt = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified),
    };

    [Fact]
    public void A_left_room_head_has_no_unread_and_the_left_lock()
    {
        var head = ToHead(Row(ChatKinds.Trip, left: Now), Guid.NewGuid(), true, true, true, false);
        Assert.Equal(0, head.Unread);
        Assert.Equal(ChatLocks.Left, head.Lock);
    }

    [Fact]
    public void A_declined_status_reads_as_request_and_times_are_utc()
    {
        var head = ToHead(Row(status: ChatRoomStatuses.Declined), Guid.NewGuid(), true, true, true, false);
        Assert.Equal(ChatRoomStatuses.Request, head.Status);
        Assert.Equal(DateTimeKind.Utc, head.LastMessageAt!.Value.Kind);
        Assert.Equal(4, head.Unread);
        Assert.Equal(9, head.LastSeq);
    }

    [Fact]
    public void A_free_sender_with_the_day_spent_gets_the_plus_lock_on_a_direct_room()
    {
        var head = ToHead(Row(), Guid.NewGuid(), isPlus: false, groupChat: false, directFree: false, directSpent: true);
        Assert.Equal(ChatLocks.Plus, head.Lock);
    }

    [Fact]
    public void An_owner_only_trip_room_locks_a_member_but_not_the_owner()
    {
        var owner = Guid.NewGuid();
        var row = Row(ChatKinds.Trip);
        row.OnlyOwnerSends = true;
        row.TripOwnerId = owner;
        Assert.Equal(ChatLocks.OwnerOnly, ToHead(row, Guid.NewGuid(), true, true, true, false).Lock);
        Assert.Equal(ChatLocks.None, ToHead(row, owner, true, true, true, false).Lock);
    }

    [Fact]
    public void A_read_only_outing_room_takes_the_read_only_lock()
    {
        var row = Row(ChatKinds.Trip);
        row.ReadOnly = true;
        Assert.Equal(OutingChatLocks.ReadOnly, ToHead(row, Guid.NewGuid(), true, true, true, false).Lock);
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it: the generated SQL must run on Postgres.
public class SocialChatSyncIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Both_head_statements_run_and_a_stranger_has_no_heads()
    {
        await using var ctx = CreateContext();
        var me = SocialSql.Uuid("me", Guid.NewGuid());
        var take = SocialSql.Int("take", 101);
        Assert.Empty(await ctx.Database.SqlQueryRaw<SyncRow>(SqlFor(false), me, take).ToListAsync());
        Assert.Empty(await ctx.Database.SqlQueryRaw<SyncRow>(SqlFor(true), SocialSql.Uuid("me", Guid.NewGuid()),
            SocialSql.Int("take", 101), SocialSql.At("since", DateTime.UtcNow.AddMinutes(-5))).ToListAsync());
    }
}
