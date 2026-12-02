using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// PUT /social/me/event-city, own district part (owner decision 1): the district of the device point is stored by the server,
// also when no catalog city is within 30 km; a different district waits 6 hours; a point outside every active district answers
// inDistrict false and clears the stored one only after 6 hours. The test points are far from every catalog city on purpose.
public class OwnDistrictEventCityTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> SeekerAsync(bool profile = true)
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        if (profile) await SocialSeed.ProfileAsync(ctx, me);
        return me;
    }

    private async Task<Guid> SquareAsync(double lat, double lng, bool active = true)
    {
        await using var ctx = CreateContext();
        return await DistrictSquares.AddAsync(ctx, lat, lng, active);
    }

    private async Task<UserProfile> ProfileAsync(Guid me)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserProfile>().AsNoTracking().FirstAsync(p => p.UserId == me);
    }

    private async Task AgeAsync(Guid me, int hours)
    {
        await using var ctx = CreateContext();
        await ctx.Set<UserProfile>().Where(p => p.UserId == me)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.OwnDistrictSetAt, DateTime.UtcNow.AddHours(-hours)));
    }

    [IntegrationFact]
    public async Task A_point_inside_a_district_is_stored_also_when_no_city_is_within_30_km()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareAsync(lat, lng);
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, lat, lng);

        Assert.True(r.Ok, r.ErrorType);
        Assert.True(r.Value!.InDistrict);
        Assert.Equal(district, r.Value.District!.Id);
        Assert.StartsWith("Square ", r.Value.District.Name);
        Assert.False(r.Value.WithinGuard);
        Assert.Null(r.Value.EventCity);
        var stored = await ProfileAsync(me);
        Assert.Equal(district, stored.OwnDistrictId);
        Assert.NotNull(stored.OwnDistrictSetAt);
        Assert.Null(stored.EventCityKey);
    }

    [IntegrationFact]
    public async Task A_point_just_outside_the_border_stores_the_nearest_active_district()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareAsync(lat, lng);
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, lat, lng + DistrictSquares.Half + 0.02);
        Assert.True(r.Value!.InDistrict);
        Assert.Equal(district, r.Value.District!.Id);
        Assert.Equal(district, (await ProfileAsync(me)).OwnDistrictId);
    }

    [IntegrationFact]
    public async Task A_different_district_waits_6_hours_and_the_same_one_is_a_no_op()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var a = await SquareAsync(lat, lng);
        var b = await SquareAsync(lat + 1, lng);
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);

        Assert.Equal(a, (await kit.Service.SetEventCityAsync(me, lat, lng)).Value!.District!.Id);
        var firstSetAt = (await ProfileAsync(me)).OwnDistrictSetAt;
        Assert.Equal(a, (await kit.Service.SetEventCityAsync(me, lat + 0.05, lng)).Value!.District!.Id);
        Assert.Equal(firstSetAt, (await ProfileAsync(me)).OwnDistrictSetAt);

        var early = await kit.Service.SetEventCityAsync(me, lat + 1, lng);
        Assert.True(early.Value!.InDistrict);
        Assert.Equal(a, early.Value.District!.Id);
        Assert.Equal(a, (await ProfileAsync(me)).OwnDistrictId);

        await AgeAsync(me, 5);
        Assert.Equal(a, (await kit.Service.SetEventCityAsync(me, lat + 1, lng)).Value!.District!.Id);

        await AgeAsync(me, 7);
        var late = await kit.Service.SetEventCityAsync(me, lat + 1, lng);
        Assert.Equal(b, late.Value!.District!.Id);
        Assert.Equal(b, (await ProfileAsync(me)).OwnDistrictId);
    }

    [IntegrationFact]
    public async Task Outside_every_active_district_answers_inDistrict_false_and_stores_nothing()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        await SquareAsync(lat, lng, active: false);
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, lat, lng);
        Assert.True(r.Ok, r.ErrorType);
        Assert.False(r.Value!.InDistrict);
        Assert.Null(r.Value.District);
        var stored = await ProfileAsync(me);
        Assert.Null(stored.OwnDistrictId);
        Assert.Null(stored.OwnDistrictSetAt);
    }

    [IntegrationFact]
    public async Task Leaving_every_district_keeps_the_stored_one_for_6_hours_then_clears_it()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var a = await SquareAsync(lat, lng);
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        await kit.Service.SetEventCityAsync(me, lat, lng);

        var early = await kit.Service.SetEventCityAsync(me, lat + 0.5, lng);
        Assert.False(early.Value!.InDistrict);
        Assert.Equal(a, early.Value.District!.Id);
        Assert.Equal(a, (await ProfileAsync(me)).OwnDistrictId);

        await AgeAsync(me, 7);
        var late = await kit.Service.SetEventCityAsync(me, lat + 0.5, lng);
        Assert.False(late.Value!.InDistrict);
        Assert.Null(late.Value.District);
        Assert.Null((await ProfileAsync(me)).OwnDistrictId);

        var back = await kit.Service.SetEventCityAsync(me, lat, lng);
        Assert.Equal(a, back.Value!.District!.Id);
    }

    [IntegrationFact]
    public async Task A_stored_district_that_is_no_longer_active_is_replaced_at_once()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var a = await SquareAsync(lat, lng);
        var b = await SquareAsync(lat + 1, lng);
        await using (var first = CreateContext())
            await new ProfileKit(first).Service.SetEventCityAsync(me, lat, lng);
        await using (var off = CreateContext())
            await off.Set<District>().Where(d => d.Id == a).ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, false));

        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, lat + 1, lng);
        Assert.Equal(b, r.Value!.District!.Id);
        Assert.Equal(b, (await ProfileAsync(me)).OwnDistrictId);
    }

    [IntegrationFact]
    public async Task A_dead_city_catalog_still_stores_the_own_district()
    {
        var me = await SeekerAsync();
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareAsync(lat, lng);
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        var down = new SocialProfileService(ctx, kit.Limits, kit.Facts, kit.Reconcile, new FriendRelationReader(ctx), kit.Views,
            new ReturningAccount(ctx), new OneCityResolver(available: false), kit.Districts, kit.Plus, TimeProvider.System,
            NullLogger<SocialProfileService>.Instance);
        Assert.Equal(SocialErrorTypes.CityCatalogUnavailable, (await down.SetEventCityAsync(me, lat, lng)).ErrorType);
        Assert.Equal(district, (await ProfileAsync(me)).OwnDistrictId);
    }

    [IntegrationFact]
    public async Task Without_a_profile_it_is_profile_required()
    {
        var me = await SeekerAsync(profile: false);
        var (lat, lng) = DistrictSquares.FarPoint();
        await SquareAsync(lat, lng);
        await using var ctx = CreateContext();
        var r = await new ProfileKit(ctx).Service.SetEventCityAsync(me, lat, lng);
        Assert.Equal(SocialErrorTypes.ProfileRequired, r.ErrorType);
    }

    [Fact]
    public void The_guard_is_the_event_city_rule_and_the_point_is_never_a_parameter_of_the_write()
    {
        var sql = SocialProfileService.OwnDistrictSql;
        Assert.Contains($"interval '{OutingLimits.EventCityChangeHours} hours'", sql);
        Assert.Contains("\"OwnDistrictId\" IS DISTINCT FROM @district", sql);
        Assert.DoesNotContain("@lat", sql);
        Assert.DoesNotContain("@lng", sql);
        var columns = typeof(UserProfile).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(columns, c => c.Contains("Latitude") || c.Contains("Longitude"));
    }
}
