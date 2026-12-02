using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Retention.GroupA;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

public class ChatPerfFixGuardTests
{
    [Fact]
    public void Room_list_keyset_and_order_use_the_member_room_id_like_the_index()
    {
        Assert.Equal(""" AND (mm."SortAt", mm."RoomId") < (@at, @id)""", SocialChatService.ListKeyset);
        Assert.Equal(""" ORDER BY mm."SortAt" DESC, mm."RoomId" DESC LIMIT @take""", SocialChatService.ListOrder);
    }

    [Fact]
    public void Account_deletion_removes_direct_rooms_in_two_index_served_arms()
    {
        foreach (var sql in new[] { SocialDeletionParticipant.RoomsLowSql, SocialDeletionParticipant.RoomsHighSql })
        {
            Assert.DoesNotContain(" OR ", sql);
            Assert.Contains($"\"Kind\" = '{ChatKinds.Direct}'", sql);
        }
        Assert.Contains("\"PairLowId\" = @me", SocialDeletionParticipant.RoomsLowSql);
        Assert.Contains("\"PairHighId\" = @me", SocialDeletionParticipant.RoomsHighSql);
    }

    [Fact]
    public void Notice_tab_page_has_no_first_or_keyset_branch()
    {
        Assert.DoesNotContain("@first", NoticeReader.TabFirstPageSql);
        Assert.DoesNotContain("@at", NoticeReader.TabFirstPageSql);
        Assert.DoesNotContain("@first", NoticeReader.TabNextPageSql);
        Assert.Contains("""AND (n."UpdatedAt", n."Id") < (@at, @id)""", NoticeReader.TabNextPageSql);
        Assert.Contains("""ORDER BY n."UpdatedAt" DESC, n."Id" DESC""", NoticeReader.TabFirstPageSql);
    }

    [Fact]
    public void Dead_hourly_inbox_purge_is_gone_and_the_live_rule_keeps_90_days()
    {
        Assert.Null(typeof(SocialChatService).Assembly.GetType("RentNearBy.Infrastructure.Services.NotificationRetentionService"));
        Assert.Null(typeof(RentNearBy.Core.Interfaces.INotificationRepository).GetMethod("PurgeOlderThanAsync"));
        Assert.Equal(90, GroupARetentionRules.NotificationEvents.DefaultDays);
        Assert.Equal("NotificationEvents", GroupARetentionRules.NotificationEvents.Table);
    }

    [Fact]
    public void Old_stay_chat_messages_have_an_id_tie_breaker()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        var src = File.ReadAllText(Path.Combine(dir!.FullName, "RentNearBy.Infrastructure", "Repositories", "MessageRepository.cs"));
        Assert.Contains(".OrderByDescending(m => m.CreatedAt)\n            .ThenByDescending(m => m.Id)", src.Replace("\r\n", "\n"));
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it.
public class ChatPerfFixIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, true), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }

    [IntegrationFact]
    public async Task Rooms_sharing_one_sort_time_across_a_page_border_are_neither_lost_nor_repeated()
    {
        var p = await PeopleAsync(5);
        await using var ctx = CreateContext();
        var rooms = new List<Guid>();
        for (var i = 1; i < p.Count; i++)
        {
            var started = await Chat(ctx).StartAsync(p[0], p[i], Guid.NewGuid(), "Hi, going to Manali too?");
            Assert.True(started.Ok, started.ErrorType);
            rooms.Add(started.Value!.Room.RoomId);
        }
        var at = DateTime.UtcNow.AddMinutes(-5);
        await ctx.Set<ChatRoomMember>().Where(m => m.UserId == p[0])
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.SortAt, at).SetProperty(m => m.ListBucket, ChatBuckets.People));

        var seen = new List<Guid>();
        (DateTime At, Guid Id)? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await Chat(ctx).RoomsAsync(p[0], ChatBuckets.People, cursor, 3);
            seen.AddRange(page.Items.Select(r => r.RoomId));
            if (page.NextCursor is null) break;
            Assert.True(KeysetCursor.TryDecode(page.NextCursor, out var cAt, out var cId));
            cursor = (cAt, cId);
        }

        Assert.Equal(rooms.Count, seen.Count);
        Assert.Equal(rooms.OrderBy(x => x), seen.OrderBy(x => x));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [IntegrationFact]
    public async Task Account_deletion_removes_direct_rooms_on_both_pair_sides_and_keeps_other_pairs()
    {
        var p = (await PeopleAsync(3)).ToList();
        await using var ctx = CreateContext();
        var ids = new List<Guid>();
        foreach (var (a, b) in new[] { (p[0], p[1]), (p[2], p[0]), (p[1], p[2]) })
        {
            var started = await Chat(ctx).StartAsync(a, b, Guid.NewGuid(), "Hi, going to Manali too?");
            Assert.True(started.Ok, started.ErrorType);
            ids.Add(started.Value!.Room.RoomId);
        }
        var sides = await ctx.Set<ChatRoom>().AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync();
        var me = p[0];
        Assert.Contains(sides, r => r.PairLowId == me || r.PairHighId == me);

        await new SocialDeletionParticipant(ctx).OnDeletingAsync(me);

        var left = await ctx.Set<ChatRoom>().AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync();
        Assert.Equal([ids[2]], left);
    }

    [IntegrationFact]
    public async Task Old_stay_chat_messages_with_the_same_time_come_back_in_the_same_order()
    {
        await using var ctx = CreateContext();
        var at = DateTime.UtcNow.AddMinutes(-1);
        var conv = new Conversation
        {
            Id = Guid.NewGuid(), RenterId = Guid.NewGuid(), OwnerId = Guid.NewGuid(), ListingType = "Stay", ListingId = Guid.NewGuid(),
            CreatedAt = at, LastMessageAt = at,
        };
        ctx.Conversations.Add(conv);
        await ctx.SaveChangesAsync();
        ctx.Messages.AddRange(Enumerable.Range(0, 4).Select(_ => new Message
        {
            Id = Guid.NewGuid(), ConversationId = conv.Id, SenderId = conv.RenterId, Type = "quick_reply", CreatedAt = at,
        }));
        await ctx.SaveChangesAsync();

        var repo = new MessageRepository(ctx);
        var first = (await repo.GetPagedForConversationAsync(conv.Id, null, null, 3)).Select(m => m.Id).ToList();
        for (var i = 0; i < 5; i++)
            Assert.Equal(first, (await repo.GetPagedForConversationAsync(conv.Id, null, null, 3)).Select(m => m.Id).ToList());
        var all = (await repo.GetPagedForConversationAsync(conv.Id, null, null, 10)).Select(m => m.Id).ToList();
        Assert.Equal(first, all.Take(3));
    }
}
