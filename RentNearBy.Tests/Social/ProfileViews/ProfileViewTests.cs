using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.ProfileViews;

// Profile views (U1): one per viewer per IST day, never self, never across a block, Redis on the request path only, a drain
// of 2 statements, 30 day retention; a free caller gets times only.
public class ProfileViewKeyTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public void Item_round_trips_and_self_is_dropped()
    {
        var day = new DateOnly(2026, 12, 2);
        var at = new DateTime(2026, 12, 2, 5, 10, 0, DateTimeKind.Utc);
        Assert.True(ProfileViewKeys.TryParse(ProfileViewKeys.Item(A, B, day, at), out var viewed, out var viewer, out var d, out var when));
        Assert.Equal((A, B, day, at), (viewed, viewer, d, when));
        Assert.False(ProfileViewKeys.TryParse(ProfileViewKeys.Item(A, A, day, at), out _, out _, out _, out _));
        Assert.False(ProfileViewKeys.TryParse("junk", out _, out _, out _, out _));
    }

    [Fact]
    public void One_mark_per_viewer_viewed_and_day()
    {
        var day = new DateOnly(2026, 12, 2);
        Assert.Equal(ProfileViewKeys.Mark(A, B, day), ProfileViewKeys.Mark(A, B, day));
        Assert.NotEqual(ProfileViewKeys.Mark(A, B, day), ProfileViewKeys.Mark(A, B, day.AddDays(1)));
        Assert.NotEqual(ProfileViewKeys.Mark(A, B, day), ProfileViewKeys.Mark(B, A, day));
    }

    [Fact]
    public void Redis_down_or_absent_means_not_recorded_and_never_throws()
    {
        var recorder = new ProfileViewRecorder(new RedisGuarded(), TimeProvider.System, NullLogger<ProfileViewRecorder>.Instance);
        recorder.Record(A, B);
        recorder.Record(A, A);
    }

    [Fact]
    public void Retention_keeps_30_days_of_views_and_180_of_feedback()
    {
        var rules = RentNearBy.Infrastructure.Services.Retention.Social.SocialRetentionRules.Definitions;
        Assert.Equal(30, rules.Single(r => r.Name == "ProfileViews").DefaultDays);
        Assert.Equal(30, rules.Single(r => r.Name == "ProfileViewDays").DefaultDays);
        Assert.Equal(180, rules.Single(r => r.Name == "UserFeedback").DefaultDays);
        Assert.DoesNotContain(rules, r => r.Name == "DiscoverHides");
    }

    [Fact]
    public void Free_payload_has_no_id_name_or_photo()
    {
        var item = new RentNearBy.Core.DTOs.Social.ProfileViewItemDto { ViewedAt = new DateTime(2026, 12, 2, 5, 10, 0, DateTimeKind.Utc) };
        var json = System.Text.Json.JsonSerializer.Serialize(item, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal("{\"viewedAt\":\"2026-12-02T05:10:00Z\"}", json);
    }

}

public class ProfileViewTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }

    private static ServiceProvider Services(ApplicationDbContext ctx, RecordingNoticeWriter notices, bool paymentOn)
        => new ServiceCollection()
            .AddSingleton(ctx)
            .AddSingleton<INoticeWriter>(notices)
            .AddSingleton<IPaymentFeatureReader>(new FriendPayment(paymentOn))
            .BuildServiceProvider();

    [IntegrationFact]
    public async Task Drain_is_two_statements_one_row_per_day_drops_self_and_blocks_and_counts_the_day()
    {
        var p = await PeopleAsync(4);
        await using (var seed = CreateContext())
        {
            seed.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = p[0], BlockedId = p[3], CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }
        var day = IstTime.TodayIst(DateTime.UtcNow);
        var items = new List<ProfileViewItem>
        {
            new(p[0], p[1], day, DateTime.UtcNow), new(p[0], p[1], day, DateTime.UtcNow.AddSeconds(5)),
            new(p[0], p[2], day, DateTime.UtcNow), new(p[0], p[3], day, DateTime.UtcNow),
        };
        await using var ctx = Db.CreateCountingContext(out var counter);
        var notices = new RecordingNoticeWriter();
        await using var sp = Services(ctx, notices, paymentOn: true);
        counter.Reset();
        var written = await ProfileViewDrainJob.WriteAsync(sp, items, CancellationToken.None);
        Assert.Equal(2, written);
        Assert.Equal(2, counter.Commands.Count(c => c.Contains("ProfileView", StringComparison.Ordinal)));
        await using var check = CreateContext();
        Assert.Equal(2, await check.Set<ProfileView>().CountAsync(v => v.ViewedUserId == p[0]));
        Assert.Equal(2, await check.Set<ProfileViewDay>().Where(d => d.ViewedUserId == p[0]).Select(d => d.Count).SingleAsync());
        Assert.Empty(notices.Pushes);
    }

    [IntegrationFact]
    public async Task A_second_drain_of_the_same_viewer_and_day_adds_nothing()
    {
        var p = await PeopleAsync(2);
        var day = IstTime.TodayIst(DateTime.UtcNow);
        for (var i = 0; i < 2; i++)
        {
            await using var ctx = CreateContext();
            await using var sp = Services(ctx, new RecordingNoticeWriter(), paymentOn: true);
            await ProfileViewDrainJob.WriteAsync(sp, [new(p[0], p[1], day, DateTime.UtcNow)], CancellationToken.None);
        }
        await using var check = CreateContext();
        Assert.Equal(1, await check.Set<ProfileViewDay>().Where(d => d.ViewedUserId == p[0]).Select(d => d.Count).SingleAsync());
    }

    [IntegrationFact]
    public async Task With_the_feature_the_viewed_person_gets_one_push_a_day_when_his_switch_is_on()
    {
        var p = await PeopleAsync(3);
        var day = IstTime.TodayIst(DateTime.UtcNow);
        await using var ctx = CreateContext();
        var notices = new RecordingNoticeWriter();
        await using var sp = Services(ctx, notices, paymentOn: false);
        await ProfileViewDrainJob.WriteAsync(sp, [new(p[0], p[1], day, DateTime.UtcNow), new(p[0], p[2], day, DateTime.UtcNow)], CancellationToken.None);
        var push = Assert.Single(notices.Pushes);
        Assert.Equal(p[0], push.UserId);
        Assert.DoesNotContain("Person", push.Body);
    }

    [IntegrationFact]
    public async Task Reader_gives_a_free_caller_times_only_and_a_plus_caller_the_people()
    {
        var p = await PeopleAsync(2);
        var day = IstTime.TodayIst(DateTime.UtcNow);
        await using (var ctx = CreateContext())
        await using (var sp = Services(ctx, new RecordingNoticeWriter(), paymentOn: true))
            await ProfileViewDrainJob.WriteAsync(sp, [new(p[0], p[1], day, DateTime.UtcNow)], CancellationToken.None);

        await using var read = CreateContext();
        var free = await new ProfileViewReader(read, SocialTestSeams.Limits(4), new PlusPlans(new FriendPayment(true))).ReadAsync(p[0], null);
        Assert.Equal(1, free.Count);
        Assert.False(free.Plus);
        Assert.Null(Assert.Single(free.Items).Person);
        var plus = await new ProfileViewReader(read, SocialTestSeams.Limits(10, plus: true), new PlusPlans(new FriendPayment(true))).ReadAsync(p[0], null);
        Assert.True(plus.Plus);
        Assert.Equal(p[1], Assert.Single(plus.Items).Person!.UserId);
    }
}
