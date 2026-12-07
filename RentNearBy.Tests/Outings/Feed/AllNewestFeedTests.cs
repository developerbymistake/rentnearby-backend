using System.Reflection;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Feed;

// Join a Trip "All" (kind=all&sort=new): plans, rides and the events of one district in ONE stream, newest created first,
// on two index ranges, one shared page per event scope, and the personal rows of the three single-kind lists.
public class AllNewestFeedTests
{
    private static readonly Guid District = new("fdd36ed4-90b2-547c-a735-ba175ca0e511");
    private const string DistrictPart = "edfdd36ed490b2547ca735ba175ca0e511";

    private static string Sql(string field)
        => (string)typeof(OutingFeedReader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void One_shared_page_per_event_scope_and_who()
    {
        var own = FeedPageSpec.Newest(null, EventScope.InDistrict(District));
        Assert.Equal(FeedShape.AllNewest, own.Shape);
        Assert.Null(own.DistrictId);
        Assert.Equal($"pf2:a:n:all:{DistrictPart}:x:0", own.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.Equal("pf2:a:n:all:e0:x:0", FeedPageSpec.Newest(null, EventScope.None).Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault));
        Assert.NotEqual(own.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault),
            FeedPageSpec.Newest("F", EventScope.InDistrict(District)).Key(FeedKinds.WireAll, "F", null, OutingLimits.PageDefault));
        Assert.True(OutingFeedReader.Cacheable(own, 1, OutingLimits.PageDefault));
        Assert.Throws<ArgumentException>(() => FeedPageSpec.Newest(null, EventScope.All));
    }

    [Fact]
    public void Public_statement_merges_two_bounded_newest_ranges()
    {
        var sql = Sql("AllNewestSql");
        Assert.Contains("t.\"Kind\" <> 'E'", sql);
        Assert.Contains("t.\"Kind\" = 'E' AND t.\"DistrictId\" = @eventDistrict", sql);
        Assert.Equal(2, sql.Split("(t.\"CreatedAt\", t.\"Id\") < (@at, @id)").Length - 1);
        Assert.Equal(2, sql.Split("ORDER BY t.\"CreatedAt\" DESC, t.\"Id\" DESC LIMIT @take").Length - 1);
        Assert.Equal(2, sql.Split("(@who::text IS NULL OR t.\"JoinGender\" = @who)").Length - 1);
        Assert.Contains("UNION ALL", sql);
        Assert.EndsWith("ORDER BY x.\"SortAt\" DESC, x.\"Id\" DESC LIMIT @take", sql.TrimEnd());
        Assert.Equal(2, sql.Split(OutingSql.LivePublic("t")).Length - 1);
        Assert.DoesNotContain("@allEvents", sql);
        Assert.DoesNotContain("{", sql);
    }

    [Fact]
    public void Personal_rows_are_the_union_of_the_plan_ride_and_district_event_lists()
    {
        var spec = FeedPageSpec.Newest(null, EventScope.InDistrict(District));
        var mine = OutingFeedReader.PersonalSql(spec);
        Assert.Contains("t.\"Kind\" <> 'E' OR t.\"DistrictId\" = @eventDistrict", mine);
        Assert.Contains("(@who::text IS NULL OR t.\"JoinGender\" = @who)", mine);
        Assert.Contains("ORDER BY c.\"CreatedAt\" DESC, c.\"Id\" DESC LIMIT @take", mine);
    }

    [Fact]
    public void Newest_order_and_first_cursor()
    {
        Assert.Equal(FeedOrder.Newest, OutingFeedReader.OrderOf(FeedShape.AllNewest));
        Assert.Equal(OutingFeedReader.OrderOf(FeedShape.PlansAll), OutingFeedReader.OrderOf(FeedShape.AllNewest));
        var now = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(OutingFeedReader.FirstAt(FeedShape.PlansAll, now), OutingFeedReader.FirstAt(FeedShape.AllNewest, now));
        Assert.Equal(OutingFeedReader.FirstId(FeedShape.PlansAll), OutingFeedReader.FirstId(FeedShape.AllNewest));
    }

    // A plan, a ride and an event of the shared page and the viewer's own friends-only row interleave by CreatedAt only.
    [Fact]
    public async Task Merge_interleaves_kinds_and_own_rows_newest_first()
    {
        var t0 = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc).Ticks;
        FeedRank R(int minutesAgo, int id) => new(t0 - TimeSpan.FromMinutes(minutesAgo).Ticks, new Guid(id, 0, 0, new byte[8]), 0);
        var (plan, ride, own, evt) = (R(1, 1), R(2, 2), R(3, 3), R(4, 4));
        var shared = new FeedIdPage([plan.Id, ride.Id, evt.Id], null)
        {
            Keys = [new FeedSortKey(plan.Ticks, 0), new FeedSortKey(ride.Ticks, 0), new FeedSortKey(evt.Ticks, 0)],
        };
        var page = await FeedMerge.MergeAsync(FeedOrder.Newest, null, "", shared, [own], 10,
            _ => Task.FromResult(FeedIdPage.Empty), _ => "signed");
        Assert.Equal([plan.Id, ride.Id, own.Id, evt.Id], page.Ids);
        Assert.Null(page.NextCursor);
    }
}
