using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Nudges;

public class NudgeRulesTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly DateOnly Sunday = new(2026, 12, 6);

    private static DateTime Ist(DateOnly day, int hour, int minute = 0) => IstTime.AtUtc(day, hour, minute);

    [Fact]
    public void Waiting_row_goes_with_the_last_open_request_and_its_count_is_read_live()
    {
        foreach (var sql in new[] { FriendDb.DeleteRequestNoticesSql, FriendRequestExpiryJob.ExpireBatchSql })
            Assert.Contains($"'{NoticeKinds.FriendReqWaiting}'", sql);
        Assert.Contains($"WHEN n.\"Kind\" = '{NoticeKinds.FriendReqWaiting}' THEN", NoticeReader.TabFirstPageSql);
    }

    [Theory]
    [InlineData(7, 59, false)]
    [InlineData(8, 0, true)]
    [InlineData(11, 59, true)]
    [InlineData(12, 0, false)]
    [InlineData(23, 0, false)]
    public void Views_window_is_08_to_12_ist(int hour, int minute, bool send)
        => Assert.Equal(send, ProfileViewsDailyJob.MaySend(Ist(Sunday, hour, minute)));

    [Theory]
    [InlineData(0, 11, 0, true)]
    [InlineData(0, 14, 59, true)]
    [InlineData(0, 10, 59, false)]
    [InlineData(0, 15, 0, false)]
    [InlineData(1, 11, 0, false)]
    [InlineData(-1, 11, 0, false)]
    public void Friend_window_is_sunday_11_to_15_ist(int daysFromSunday, int hour, int minute, bool send)
    {
        Assert.Equal(DayOfWeek.Sunday, Sunday.DayOfWeek);
        Assert.Equal(send, FriendRequestsWaitingJob.MaySend(Ist(Sunday.AddDays(daysFromSunday), hour, minute)));
    }

    [Fact]
    public async Task Outside_the_window_the_jobs_touch_nothing()
    {
        var clock = new RentNearBy.Tests.Social.Nudges.NudgeClock(Ist(Sunday, 20));
        Assert.Equal(0, await new ProfileViewsDailyJob(null!, null!, clock, NullLogger<ProfileViewsDailyJob>.Instance).RunAsync(CancellationToken.None));
        Assert.Equal(0, await new FriendRequestsWaitingJob(null!, null!, clock, NullLogger<FriendRequestsWaitingJob>.Instance).RunAsync(CancellationToken.None));
    }

    [Fact]
    public void The_jobs_run_daily_at_their_ist_time()
    {
        var views = new ProfileViewsDailyJob(null!, null!, TimeProvider.System, NullLogger<ProfileViewsDailyJob>.Instance);
        var friends = new FriendRequestsWaitingJob(null!, null!, TimeProvider.System, NullLogger<FriendRequestsWaitingJob>.Instance);
        Assert.Equal(("profile-views-daily", new TimeOnly(8, 0)), (views.Name, views.DailyAtIst!.Value));
        Assert.Equal(("friend-requests-waiting", new TimeOnly(11, 0)), (friends.Name, friends.DailyAtIst!.Value));
    }

    [Fact]
    public void Copy_counts_and_never_names_anyone()
    {
        Assert.Equal("1 traveller viewed your profile yesterday.", NudgePushCopy.ViewsBody(1));
        Assert.Equal("7 travellers viewed your profile yesterday.", NudgePushCopy.ViewsBody(7));
        Assert.Equal("1 person is waiting for your reply.", NudgePushCopy.FriendsBody(1));
        Assert.Equal("3 people are waiting for your reply.", NudgePushCopy.FriendsBody(3));
        Assert.Equal("The event you asked to join has no seats left. Your join request has been closed.",
            NudgePushCopy.SeatsFullBody(OutingKinds.Event));

        var views = NudgePushCopy.ProfileViews(User, 4, Sunday);
        Assert.Equal(("Your profile is getting noticed", "/profile-views", "{}", NotificationTypes.ProfileViewed),
            (views.Title, views.Route, views.ArgsJson, views.PushKind));
        var friends = NudgePushCopy.FriendsWaiting(User, 2, Sunday);
        Assert.Equal(("Friend requests are waiting", "/friend-requests", "{\"tab\":\"received\"}", NotificationTypes.FriendRequestsWaiting),
            (friends.Title, friends.Route, friends.ArgsJson, friends.PushKind));
        var request = Guid.NewGuid();
        var full = NudgePushCopy.SeatsFull(User, request, Trip, OutingKinds.Plan);
        Assert.Equal(("Seats are full", "/outing", $"{{\"tripId\":\"{Trip}\"}}", $"seatsfull:{request:N}"),
            (full.Title, full.Route, full.ArgsJson, full.Key));
        Assert.Equal("friend_requests_waiting", NotificationTypes.ToWireValue(NotificationTypes.FriendRequestsWaiting));
        Assert.Equal("join_seats_full", NotificationTypes.ToWireValue(NotificationTypes.JoinSeatsFull));
    }

    [Fact]
    public void Keys_are_one_per_user_and_day()
    {
        Assert.Equal(NudgePushCopy.ProfileViews(User, 1, Sunday).Key, NudgePushCopy.ProfileViews(User, 9, Sunday).Key);
        Assert.NotEqual(NudgePushCopy.ProfileViews(User, 1, Sunday).Key, NudgePushCopy.ProfileViews(User, 1, Sunday.AddDays(1)).Key);
        Assert.Equal($"friendwait:{User:N}:20261206", NudgePushCopy.FriendsWaiting(User, 1, Sunday).Key);
    }

    [Fact]
    public void Kinds_sit_in_their_inbox_lists_and_route_to_their_screens()
    {
        string[] added = [NoticeKinds.ProfileViewsDaily, NoticeKinds.FriendReqWaiting, NoticeKinds.JoinSeatsFull];
        Assert.All(added, k =>
        {
            Assert.True(k.Length <= 20);
            Assert.Contains($"'{k}'", NoticeKinds.SqlList);
            Assert.Contains(k, NoticeReader.KindsOfTab("all")!);
            Assert.DoesNotContain(k, NoticeKinds.Owner);
        });
        Assert.Contains(NoticeKinds.FriendReqWaiting, NoticeReader.KindsOfTab("requests")!);
        Assert.Contains(NoticeKinds.JoinSeatsFull, NoticeReader.KindsOfTab("plans")!);
        Assert.Contains(NoticeKinds.JoinSeatsFull, NoticeKinds.Outing);
        Assert.DoesNotContain(NoticeKinds.ProfileViewsDaily, NoticeKinds.Outing);

        Assert.Equal("/profile-views", NoticeRoutes.For(NoticeKinds.ProfileViewsDaily, NoticeKinds.NoTrip, null).Route);
        var friends = NoticeRoutes.For(NoticeKinds.FriendReqWaiting, NoticeKinds.NoTrip, null);
        Assert.Equal(("/friend-requests", "received"), (friends.Route, friends.Args["tab"]));
        var full = NoticeRoutes.For(NoticeKinds.JoinSeatsFull, Trip, null);
        Assert.Equal(("/outing", Trip.ToString()), (full.Route, full.Args["tripId"]));
    }

    [Fact]
    public void The_tab_row_carries_the_count_of_the_count_kinds_and_the_outing_of_seats_full()
    {
        NoticeReader.TabRow Row(string kind, Guid slot, int? amount)
            => new() { Id = Guid.NewGuid(), Kind = kind, Slot = slot, Amount = amount, UpdatedAt = DateTime.UtcNow };

        var views = NoticeReader.ToRow(Row(NoticeKinds.ProfileViewsDaily, NoticeKinds.NoTrip, 5), Sunday, false);
        Assert.Equal((5, (Guid?)null), (views.Count!.Value, views.TripId));
        Assert.Equal(2, NoticeReader.ToRow(Row(NoticeKinds.FriendReqWaiting, NoticeKinds.NoTrip, 2), Sunday, false).Count);
        var full = NoticeReader.ToRow(Row(NoticeKinds.JoinSeatsFull, Trip, null), Sunday, false);
        Assert.Equal(((int?)null, Trip), (full.Count, full.TripId!.Value));
        Assert.Null(NoticeReader.ToRow(Row(NoticeKinds.ExpenseAdded, Trip, 900), Sunday, false).Count);
        Assert.Contains("n.\"Amount\"", NoticeReader.TabFirstPageSql);
    }

    [Fact]
    public void The_job_statements_filter_who_may_be_told()
    {
        foreach (var part in new[]
                 {
                     "d.\"Day\" = @day", "d.\"Count\" > 0", "p.\"NotifyProfileViews\"", "u.\"IsActive\"", "\"DeviceTokens\"",
                     "d.\"ViewedUserId\" > @after", "ORDER BY d.\"ViewedUserId\"",
                 })
            Assert.Contains(part, ProfileViewsDailyJob.PageSql);
        foreach (var part in new[]
                 {
                     "r.\"Status\" = 'Pending'", "r.\"ExpiresAt\" > now()", "s.\"IsActive\"", "u.\"IsActive\"", "p.\"NotifyFriends\"",
                     "\"UserBlocks\"", "\"DeviceTokens\"", "r.\"ToUserId\" > @after", "ORDER BY r.\"ToUserId\"",
                 })
            Assert.Contains(part, FriendRequestsWaitingJob.PageSql);
        Assert.DoesNotContain("OutboxMessages", ProfileViewDrainJob.DaysSql);
        Assert.DoesNotContain("RETURNING", ProfileViewDrainJob.DaysSql);
    }

    [Fact]
    public void Seats_full_closes_only_waiting_requests_of_a_full_outing()
    {
        foreach (var part in new[]
                 {
                     "t.\"MemberCount\" >= t.\"Seats\"", "r.\"Status\" = 'Waiting'", "r.\"RequesterId\" <> @joiner", "'Closed'",
                     "\"Kind\" = 'JoinRequest'",
                 })
            Assert.Contains(part, OutingSeatsFull.CloseSql);
    }
}

public sealed class NudgeClock(DateTime utc) : TimeProvider
{
    public DateTime Utc { get; set; } = utc;

    public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Utc, DateTimeKind.Utc));
}
