using System.Text.Json;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Friends;

public class FriendPostRulesTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Creator = Guid.NewGuid();
    private static readonly Guid Trip = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 12, 5);

    [Fact]
    public void Plan_push_names_the_place_and_event_push_the_title_with_the_first_name_only()
    {
        var plan = FriendPostPushCopy.Posted(Me, Creator, Trip, OutingKinds.Plan, "Rohan Bisht", Day, "Nainital", null);
        Assert.Equal("New trip from Rohan", plan.Title);
        Assert.Equal("Rohan is planning a trip to Nainital.", plan.Body);
        var ev = FriendPostPushCopy.Posted(Me, Creator, Trip, OutingKinds.Event, "Rohan Bisht", Day, "Bhimtal", "Sunday trek");
        Assert.Equal("New event from Rohan", ev.Title);
        Assert.Equal("Rohan created an event: Sunday trek.", ev.Body);
        foreach (var p in new[] { plan, ev })
        {
            Assert.DoesNotContain("Bisht", p.Title + p.Body);
            Assert.Equal(NotificationTypes.FriendNewOuting, p.PushKind);
            Assert.Equal(Me, p.UserId);
            Assert.Equal($"friendnew:{Creator:N}:{Me:N}:20261205", p.Key);
            Assert.True(p.Key.Length <= 120);
            Assert.Equal(OutingRoutes.Outing, p.Route);
            Assert.Equal($"{{\"tripId\":\"{Trip}\"}}", p.ArgsJson);
            Assert.Equal($"friendnew:{Trip:N}", p.Tag);
            Assert.Equal(TimeSpan.FromHours(24), p.Expires);
        }
        Assert.Equal("Someone is planning a new trip.", FriendPostPushCopy.Posted(Me, Creator, Trip, OutingKinds.Plan, null, Day, null, " ").Body);
        Assert.Equal("Rohan created a new event.", FriendPostPushCopy.Posted(Me, Creator, Trip, OutingKinds.Event, "Rohan", Day, "Bhimtal", null).Body);
    }

    [Fact]
    public void Push_type_is_a_traveller_buddy_push_with_a_wire_value()
    {
        Assert.Equal("friend_new_outing", NotificationTypes.ToWireValue(NotificationTypes.FriendNewOuting));
        Assert.Contains(NotificationTypes.FriendNewOuting, NotificationTypes.BuddyPushKinds);
        Assert.Contains(NotificationTypes.FriendNewOuting, TravellerOnly.NotificationTypes);
    }

    [Fact]
    public void Notice_kind_is_a_plan_tab_outing_kind_that_goes_with_the_outing_and_opens_its_page()
    {
        Assert.Contains(NoticeKinds.FriendPosted, NoticeKinds.All);
        Assert.Contains(NoticeKinds.FriendPosted, NoticeKinds.Social);
        Assert.Contains(NoticeKinds.FriendPosted, NoticeReader.KindsOfTab(NoticeTabs.Plans)!);
        Assert.Contains(NoticeKinds.FriendPosted, NoticeReader.KindsOfTab(NoticeTabs.All)!);
        Assert.Contains(NoticeKinds.FriendPosted, RentNearBy.Infrastructure.Services.Outings.OutingNotices.GoneKinds);
        var route = NoticeRoutes.For(NoticeKinds.FriendPosted, Trip, null);
        Assert.Equal(OutingRoutes.Outing, route.Route);
        Assert.Equal(Trip.ToString(), route.Args["tripId"]);
    }

    [Fact]
    public void Row_carries_the_place_only_when_the_reader_gave_one()
    {
        NoticeReader.TabRow Row(string? title, string? place) => new()
        {
            Id = Guid.NewGuid(), Kind = NoticeKinds.FriendPosted, Slot = Trip, TripTitle = title, PlaceName = place, TripKind = OutingKinds.Plan,
        };
        var seen = NoticeReader.ToRow(Row("Lake weekend", "Nainital"), Day, false);
        Assert.Equal(Trip, seen.TripId);
        Assert.Equal("Nainital", seen.PlaceName);
        Assert.Contains("\"placeName\":\"Nainital\"", JsonSerializer.Serialize(seen, OutingModel.Wire));
        var gone = NoticeReader.ToRow(Row(null, null), Day, false);
        Assert.Null(gone.TripTitle);
        Assert.DoesNotContain("placeName", JsonSerializer.Serialize(gone, OutingModel.Wire));
        Assert.DoesNotContain("placeName", JsonSerializer.Serialize(new NoticeRowDto(), OutingModel.Wire));
    }

    [Fact]
    public void Reader_takes_the_place_from_the_checked_join_only()
    {
        var sql = NoticeReader.TabFirstPageSql;
        Assert.Contains("starts_with(t.\"PlaceRef\", 'spot:')", sql);
        Assert.Contains("AS \"PlaceName\"", sql);
        Assert.DoesNotContain("k.\"PlaceName\"", sql);
        Assert.DoesNotContain("k.\"CityName\"", sql);
        Assert.Contains($"'{NoticeKinds.PlanHidden}', '{NoticeKinds.FriendPosted}')", sql);
        Assert.Contains($"WHEN n.\"Kind\" = '{NoticeKinds.FriendPosted}' THEN", NoticeReader.FirstPageSql);
    }

    [Fact]
    public void Job_statement_is_bounded_locked_capped_in_the_database_and_filtered()
    {
        var sql = FriendPostJob.ChunkSql;
        Assert.Contains("FOR NO KEY UPDATE SKIP LOCKED", sql);
        Assert.Contains($"LIMIT {FriendPostJob.PostsPerChunk}", sql);
        Assert.Contains("t.\"FriendsNotifiedAt\" IS NULL AND t.\"Visibility\" IN ('P', 'F')", sql);
        Assert.Contains(OutingSql.ListOpen("t"), sql);
        Assert.Contains("FOR KEY SHARE OF fl SKIP LOCKED", sql);
        Assert.Contains("ON CONFLICT (\"RecipientId\", \"CreatorId\", \"DayIst\") DO NOTHING", sql);
        Assert.Contains("AT TIME ZONE 'Asia/Kolkata'", sql);
        Assert.Contains(OutingSql.NotBlocked("l", "l.\"FriendUserId\""), sql);
        Assert.Contains(OutingSql.NoBlockWithMembers("l", "l.\"FriendUserId\""), sql);
        Assert.Contains("\"TripJoinRequests\"", sql);
        Assert.Contains("\"NotifyPlanUpdates\"", sql);
        Assert.Contains("SET \"FriendsNotifiedAt\" = @now", sql);
        Assert.Equal(20, FriendPostJob.PostsPerChunk);
        Assert.Equal(50, FriendPostJob.MaxChunksPerRun);
        Assert.Equal(TimeSpan.FromHours(24), FriendPostJob.MaxAge);
    }

    [Fact]
    public void Digest_leaves_a_told_or_still_pending_friend_out()
    {
        var sql = NearbyDigestJob.ChunkSql;
        Assert.Contains($"fx.\"Kind\" = '{NoticeKinds.FriendPosted}'", sql);
        Assert.Contains("NOT (p.\"FriendsNotifiedAt\" IS NULL AND EXISTS", sql);
    }

    [Fact]
    public void Create_does_nothing_and_unfriend_and_block_remove_the_rows()
    {
        string Source(string file) => OutingModel.Sources("RentNearBy.Infrastructure").Single(f => Path.GetFileName(f.Path) == file).Text;
        var create = Source("OutingService.cs");
        Assert.DoesNotContain("FriendPost", create);
        Assert.DoesNotContain("FriendsNotifiedAt", create);
        Assert.Contains("FriendDb.DeletePairAsync", Source("FriendListService.cs"));
        Assert.Contains("FriendDb.DeletePairAsync", Source("UserBlockService.cs"));
        Assert.Contains("DeletePairNoticesSql", Source("FriendDb.cs"));
        Assert.Contains($"\"Kind\" = '{NoticeKinds.FriendPosted}'", FriendDb.DeletePairNoticesSql);
        var wiring = OutingModel.Sources("RentNearBy.Api", "Extensions").Single(f => Path.GetFileName(f.Path) == "FriendFeatureExtensions.cs").Text;
        Assert.Contains("AddScoped<IBuddyFeatureJob, FriendPostJob>", wiring);
    }
}
