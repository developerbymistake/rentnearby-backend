using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.RequestsInbox;

// GET /requests/inbox (three live sources merged, keyset stable) and GET /notices?tab= (kind sets, title hidden once the
// outing is not visible). Needs RENTNEARBY_TEST_DB; skipped without it.
public class RequestsInboxIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Inbox_merges_friend_join_and_invite_rows_newest_first_and_pages_without_gaps()
    {
        await using var ctx = CreateContext();
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var asker = await OutingJoinKit.SeekerAsync(ctx);
        var other = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.RequestsAsync(ctx, asker, [me]);
        var mine = await OutingJoinKit.OutingAsync(ctx, me);
        await OutingSeed.JoinRequestAsync(ctx, mine, me, asker);
        var theirs = await OutingJoinKit.OutingAsync(ctx, other, OutingVisibilities.InviteOnly);
        await FriendSeed.FriendsAsync(ctx, other, [me]);
        var kit = new OutingJoinKit(ctx);
        Assert.True((await kit.Invites.InviteAsync(theirs, other, [me])).Ok);

        var all = await kit.Inbox.PageAsync(me, null, 50);
        Assert.Equal(3, all.Items.Count);
        Assert.Equal([RequestInboxKinds.Invite, RequestInboxKinds.Join, RequestInboxKinds.Friend], all.Items.Select(i => i.Kind).ToList());
        Assert.Null(all.NextCursor);

        var first = await kit.Inbox.PageAsync(me, null, 2);
        Assert.NotNull(first.NextCursor);
        Assert.True(RentNearBy.Core.Models.KeysetCursor.TryRead(first.NextCursor, out var at, out var id, out var depth));
        var second = await kit.Inbox.PageAsync(me, (at, id, depth), 2);
        Assert.Equal(all.Items.Select(i => i.Id), first.Items.Concat(second.Items).Select(i => i.Id));
    }

    [IntegrationFact]
    public async Task Inbox_leaves_out_a_blocked_person()
    {
        await using var ctx = CreateContext();
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var asker = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.RequestsAsync(ctx, asker, [me]);
        ctx.Set<UserBlock>().Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = me, BlockedId = asker, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        Assert.Empty((await new OutingJoinKit(ctx).Inbox.PageAsync(me, null, 50)).Items);
    }

    [IntegrationFact]
    public async Task Notice_tabs_filter_by_kind_and_hide_the_title_of_an_outing_no_longer_visible()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var priv = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var pub = await OutingJoinKit.OutingAsync(ctx, owner);
        await BuddySeed.NoticesAsync(ctx, me, [(NoticeKinds.MemberRemoved, priv), (NoticeKinds.JoinAccepted, pub)]);
        await BuddySeed.NoticesAsync(ctx, me, [(NoticeKinds.FriendRequest, NoticeKinds.NoTrip)]);
        var reader = new OutingJoinKit(ctx).NoticeReader;

        var plans = await reader.TabPageAsync(me, NoticeTabs.Plans, null, 50);
        Assert.Equal(2, plans.Items.Count);
        Assert.Null(plans.Items.Single(i => i.Kind == NoticeKinds.MemberRemoved).TripTitle);
        Assert.NotNull(plans.Items.Single(i => i.Kind == NoticeKinds.JoinAccepted).TripTitle);

        var requests = await reader.TabPageAsync(me, NoticeTabs.Requests, null, 50);
        Assert.Equal([NoticeKinds.FriendRequest], requests.Items.Select(i => i.Kind).ToList());
        Assert.Null(requests.Items[0].TripId);

        Assert.Equal(3, (await reader.TabPageAsync(me, NoticeTabs.All, null, 50)).Items.Count);
    }

    [IntegrationFact]
    public async Task Neutralise_removes_a_persons_outing_notices_and_keeps_the_removed_notice()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        await BuddySeed.NoticesAsync(ctx, me, [(NoticeKinds.PlanUpdated, trip), (NoticeKinds.MemberRemoved, trip)]);

        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            await new RentNearBy.Infrastructure.Services.Outings.OutingNotices(ctx).NeutraliseAsync(me, trip);
            await tx.CommitAsync();
        }
        var kinds = await ctx.Set<UserNotice>().Where(n => n.UserId == me).Select(n => n.Kind).ToListAsync();
        Assert.Equal([NoticeKinds.MemberRemoved], kinds);
    }
}
