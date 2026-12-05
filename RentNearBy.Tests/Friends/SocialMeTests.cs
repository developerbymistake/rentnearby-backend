using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// GET /social/me: at most 3 statements (head, counts, the counts of statement 3), the day's activity stamp once, under 2 KB,
// friends from the stored FriendCount, no quota and no catalog block.
public class SocialMeStatementCountTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, me);
        var others = await BuddySeed.UsersAsync(ctx, 3);
        foreach (var o in others) await SocialSeed.ProfileAsync(ctx, o);
        await FriendSeed.FriendsAsync(ctx, me, [others[0]]);
        await FriendSeed.RequestsAsync(ctx, others[1], [me]);
        return me;
    }

    [IntegrationFact]
    public async Task Three_statements_then_one_stamp_and_the_second_call_writes_nothing()
    {
        var me = await SeekerAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var kit = new ProfileKit(ctx);
        counter.Reset();
        var first = await kit.Service.GetMeAsync(me);
        Assert.Equal(4, counter.Count);
        Assert.Contains(counter.Commands, c => c.Contains("\"LastActiveDate\" = @today", StringComparison.Ordinal));
        Assert.Equal(1, first.Counts.Friends);
        Assert.Equal(1, first.Counts.FriendRequests);

        await using var again = Db.CreateCountingContext(out var counter2);
        var kit2 = new ProfileKit(again);
        counter2.Reset();
        await kit2.Service.GetMeAsync(me);
        Assert.Equal(3, counter2.Count);
        Assert.DoesNotContain(counter2.Commands, c => c.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, kit2.Reconcile.Ensures);
    }

    // V-SUB-01: not entitled, locked > 0, open < free limit. Locks are sticky: no reconcile and no second counts read.
    [IntegrationFact]
    public async Task A_free_user_with_locked_plans_and_a_free_slot_stays_inside_the_statement_budget()
    {
        var me = await SeekerAsync();
        await using (var seed = CreateContext())
        {
            for (var i = 0; i < 6; i++)
            {
                var trip = await RentNearBy.Tests.Support.Outings.OutingSeed.PlanAsync(seed, me);
                if (i < 3) await seed.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, DateTime.UtcNow));
            }
            await new ProfileKit(seed).Service.GetMeAsync(me);
        }

        await using var ctx = Db.CreateCountingContext(out var counter);
        var kit = new ProfileKit(ctx);
        counter.Reset();
        var dto = await kit.Service.GetMeAsync(me);
        Assert.False(dto.Plus.IsPlus);
        Assert.Equal((3, 3), (dto.Limits.Plans.Used, dto.Limits.Plans.Locked));
        Assert.True(dto.Limits.Plans.Used < dto.Limits.Plans.Limit);
        Assert.Equal(3, counter.Count);
        Assert.Equal(0, kit.Reconcile.Ensures);
    }

    // V-SUB-07 / V-SUB-14: limits carries nearMe as the server grants it and womenOnlyOpen from statement 2.
    [IntegrationFact]
    public async Task Limits_carry_near_me_and_the_open_women_only_flag()
    {
        var me = await SeekerAsync();
        await using (var ctx = CreateContext())
        {
            var free = (await new ProfileKit(ctx).Service.GetMeAsync(me)).Limits;
            Assert.False(free.NearMe);
            Assert.False(free.WomenOnlyOpen);
        }
        await using (var seed = CreateContext())
            await RentNearBy.Tests.Support.Outings.OutingSeed.PlanAsync(seed, me, joinGender: RentNearBy.Core.Models.Social.JoinGenders.Women);
        await using (var ctx = CreateContext())
            Assert.True((await new ProfileKit(ctx).Service.GetMeAsync(me)).Limits.WomenOnlyOpen);
    }

    [IntegrationFact]
    public async Task Event_district_is_the_own_district_only_while_it_is_active()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        Assert.Null((await new ProfileKit(ctx).Service.GetMeAsync(me)).EventDistrict);
        var active = await RentNearBy.Tests.Outings.Feed.FeedKit.DistrictRowAsync(ctx);
        var off = await RentNearBy.Tests.Outings.Feed.FeedKit.DistrictRowAsync(ctx, active: false);
        foreach (var (district, expected) in new (Guid, Guid?)[] { (active.Id, active.Id), (off.Id, null) })
        {
            await ctx.Set<UserProfile>().Where(x => x.UserId == me)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.OwnDistrictId, (Guid?)district));
            await using var read = CreateContext();
            Assert.Equal(expected, (await new ProfileKit(read).Service.GetMeAsync(me)).EventDistrict?.Id);
        }
    }

    // Payment off: the server grants Near me to everyone while plus.isPlus stays false; the flag is what the app reads.
    [Fact]
    public void Near_me_follows_the_granted_key_not_the_plus_state()
    {
        var granted = RentNearBy.Tests.Support.Social.SocialTestSeams.SeekerLimitsOf(4) with { NearMe = true };
        var dto = SocialProfileService.LimitsOf(granted, new RentNearBy.Core.Interfaces.Outings.OwnerCounts(1, 0, 0, 0, true, 0));
        Assert.False(granted.IsPlus);
        Assert.True(dto.NearMe);
        Assert.True(dto.WomenOnlyOpen);
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"nearMe\":true", json);
        Assert.Contains("\"womenOnlyOpen\":true", json);
    }

    [Fact]
    public void The_drift_pre_filter_is_the_pure_rule_with_no_sql()
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Support.Outings.OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Social", "SocialProfileService.cs"));
        Assert.Contains("OutingLockRules.Drifted(counts, limits)", src);
        Assert.DoesNotContain("LockDriftAsync", src);
    }

    [IntegrationFact]
    public async Task Payload_is_under_2_KB_and_has_no_quota_or_catalog()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        var dto = await new ProfileKit(ctx).Service.GetMeAsync(me);
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(json.Length < 2048, $"{json.Length} bytes");
        Assert.DoesNotContain("friendQuota", json);
        Assert.DoesNotContain("catalog", json);
        Assert.DoesNotContain("followers", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"serverNow\"", json);
    }

    [Fact]
    public void Statement_three_reads_only_bounded_counts()
    {
        var sql = SocialProfileService.MeCountsSql;
        Assert.Contains("LIMIT 100", sql);
        Assert.Contains("\"ProfileViewDays\"", sql);
        Assert.DoesNotContain("\"Follows\"", sql);
    }
}

public class EventCityTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, me);
        return me;
    }

    [IntegrationFact]
    public async Task First_city_is_stored_a_different_one_waits_6_hours_and_the_point_is_never_stored()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        var first = await kit.Service.SetEventCityAsync(me, OneCityResolver.Nainital.Latitude, OneCityResolver.Nainital.Longitude);
        Assert.Equal(OneCityResolver.Nainital.CityKey, first.Value!.EventCity!.Key);
        Assert.Null(first.Value.ChangeAvailableAt);

        var second = await kit.Service.SetEventCityAsync(me, OneCityResolver.Almora.Latitude, OneCityResolver.Almora.Longitude);
        Assert.Equal(OneCityResolver.Nainital.CityKey, second.Value!.EventCity!.Key);
        Assert.NotNull(second.Value.ChangeAvailableAt);

        await ctx.Set<UserProfile>().Where(p => p.UserId == me)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.EventCitySetAt, DateTime.UtcNow.AddHours(-7)));
        var third = await kit.Service.SetEventCityAsync(me, OneCityResolver.Almora.Latitude, OneCityResolver.Almora.Longitude);
        Assert.Equal(OneCityResolver.Almora.CityKey, third.Value!.EventCity!.Key);

        var columns = typeof(UserProfile).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(columns, c => c.Contains("Latitude") || c.Contains("Longitude"));
    }

    [IntegrationFact]
    public async Task Outside_every_city_answers_withinGuard_false_and_changes_nothing()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, 10, 10);
        Assert.False(r.Value!.WithinGuard);
        Assert.Null(r.Value.EventCity);
    }

    [IntegrationFact]
    public async Task Catalog_down_is_503_CityCatalogUnavailable()
    {
        var me = await SeekerAsync();
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        var down = new SocialProfileService(ctx, kit.Limits, kit.Facts, kit.Reconcile, new RentNearBy.Infrastructure.Services.Friends.FriendRelationReader(ctx),
            kit.Views, new RentNearBy.Infrastructure.Services.Friends.ReturningAccount(ctx), new OneCityResolver(available: false), kit.Districts, kit.Plus, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SocialProfileService>.Instance);
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, (await down.SetEventCityAsync(me, 29.38, 79.45)).ErrorType);
    }
}

public class PlusBadgeTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task The_switch_is_stored_and_answered()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await SocialSeed.ProfileAsync(seed, me);
        }
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetPlusBadgeAsync(me, false);
        Assert.False(r.Value!.ShowBadge);
        Assert.False(await ctx.Set<UserProfile>().Where(p => p.UserId == me).Select(p => p.ShowPlusBadge).SingleAsync());
    }

    [IntegrationFact]
    public async Task No_profile_is_ProfileRequired()
    {
        Guid me;
        await using (var seed = CreateContext())
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
        await using var ctx = CreateContext();
        Assert.Equal(SocialErrorTypes.ProfileRequired, (await new ProfileKit(ctx).Service.SetPlusBadgeAsync(me, true)).ErrorType);
    }
}

public class PrivacySwitchTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Renamed_and_new_switches_are_stored_and_message_policy_is_Everyone_or_Friends()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await SocialSeed.ProfileAsync(seed, me);
        }
        await using var ctx = CreateContext();
        var svc = new ProfileKit(ctx).Service;
        var r = await svc.UpdatePrivacyAsync(me, new UpdatePrivacyRequest
        {
            MessagePolicy = MessagePolicies.Friends, NotifyFriends = false, NotifyPlanUpdates = false, NotifyProfileViews = false,
        });
        Assert.True(r.Ok);
        Assert.Equal(MessagePolicies.Friends, r.Value!.MessagePolicy);
        Assert.False(r.Value.NotifyFriends);
        Assert.False(r.Value.NotifyPlanUpdates);
        Assert.False(r.Value.NotifyProfileViews);
        Assert.Equal(SocialErrorTypes.InvalidProfile, (await svc.UpdatePrivacyAsync(me, new UpdatePrivacyRequest { MessagePolicy = "Following" })).ErrorType);
    }
}
