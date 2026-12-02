using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Buddy.Be4;

// SEC3-1: a member who stops being a member (removed, blocked, left) keeps no expense notice and never reads a live expense title.
public class FormerMemberExpenseNoticeRulesTests
{
    [Fact]
    public void Remove_block_and_leave_delete_the_expense_rows_by_the_one_rule()
    {
        Assert.All(NoticeKinds.GoneOnRemove, k => Assert.Contains(k, OutingNotices.GoneKinds));
        Assert.Contains(NoticeKinds.ExpenseAdded, OutingNotices.GoneKinds);
        Assert.Contains(NoticeKinds.ShareChanged, OutingNotices.GoneKinds);
        Assert.DoesNotContain(NoticeKinds.MemberRemoved, OutingNotices.GoneKinds);
        Assert.DoesNotContain(NoticeKinds.PaymentSaidPaid, OutingNotices.GoneKinds);
        Assert.DoesNotContain(NoticeKinds.SettleReminder, OutingNotices.GoneKinds);
        Assert.DoesNotContain(NoticeKinds.PaymentNotReceived, OutingNotices.GoneKinds);
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it.
public class FormerMemberExpenseNoticeTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static async Task ExpenseNoticeAsync(Microsoft.EntityFrameworkCore.DbContext ctx, Guid user, Guid trip, Guid owner, Guid expense, string kind)
    {
        var now = DateTime.UtcNow;
        ctx.Set<UserNotice>().Add(new UserNotice
        {
            Id = Guid.NewGuid(), UserId = user, Kind = kind, TripId = trip, ActorUserId = owner, RefId = expense, Amount = 500,
            CreatedAt = now, UpdatedAt = now,
        });
        await ctx.SaveChangesAsync();
    }

    [IntegrationFact]
    public async Task A_removed_member_reads_no_expense_notice()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var member = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Public);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        var expense = (await BuddySeed.ExpensesAsync(ctx, trip, owner, 1, [owner, member]))[0];
        await ExpenseNoticeAsync(ctx, member, trip, owner, expense, NoticeKinds.ExpenseAdded);
        await ExpenseNoticeAsync(ctx, member, trip, owner, expense, NoticeKinds.ShareChanged);
        var kit = new OutingJoinKit(ctx);

        var removed = await kit.Members.RemoveAsync(trip, owner, member);
        Assert.True(removed.Ok, removed.ErrorType);

        Assert.False(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == member
            && (n.Kind == NoticeKinds.ExpenseAdded || n.Kind == NoticeKinds.ShareChanged)));
        var page = await kit.NoticeReader.PageAsync(member, true, null, 50);
        Assert.DoesNotContain(page.Items, i => i.Kind is NoticeKinds.ExpenseAdded or NoticeKinds.ShareChanged);
        Assert.All(page.Items, i => Assert.Null(i.RefTitle));
        Assert.Contains(page.Items, i => i.Kind == NoticeKinds.MemberRemoved);
    }

    [IntegrationFact]
    public async Task A_member_who_leaves_loses_his_expense_notices_by_the_same_rule()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var member = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Public);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
        var expense = (await BuddySeed.ExpensesAsync(ctx, trip, owner, 1, [owner, member]))[0];
        await ExpenseNoticeAsync(ctx, member, trip, owner, expense, NoticeKinds.ExpenseAdded);

        Assert.True((await new OutingJoinKit(ctx).Members.LeaveAsync(trip, member)).Ok);

        Assert.False(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == member && n.Kind == NoticeKinds.ExpenseAdded));
    }

    [IntegrationFact]
    public async Task The_reader_shows_no_expense_title_to_a_former_member_even_if_a_row_is_left()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var member = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Public);
        await BuddySeed.MembersAsync(ctx, trip, owner, [member], TripMemberStatuses.Removed);
        var expense = (await BuddySeed.ExpensesAsync(ctx, trip, owner, 1, [owner, member]))[0];
        await ExpenseNoticeAsync(ctx, member, trip, owner, expense, NoticeKinds.ExpenseAdded);
        await ctx.Set<TripExpense>().Where(e => e.Id == expense).ExecuteUpdateAsync(s => s.SetProperty(e => e.Title, "Renamed after removal"));

        var page = await new OutingJoinKit(ctx).NoticeReader.PageAsync(member, true, null, 50);
        Assert.Null(page.Items.Single(i => i.Kind == NoticeKinds.ExpenseAdded).RefTitle);

        var joined = await OutingJoinKit.SeekerAsync(ctx);
        await BuddySeed.MembersAsync(ctx, trip, owner, [joined]);
        await ExpenseNoticeAsync(ctx, joined, trip, owner, expense, NoticeKinds.ExpenseAdded);
        var joinedPage = await new OutingJoinKit(ctx).NoticeReader.PageAsync(joined, true, null, 50);
        Assert.Equal("Renamed after removal", joinedPage.Items.Single(i => i.Kind == NoticeKinds.ExpenseAdded).RefTitle);
    }
}
