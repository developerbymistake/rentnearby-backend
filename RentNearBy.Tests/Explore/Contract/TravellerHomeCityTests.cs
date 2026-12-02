using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Explore.Contract;

// GET /social/travellers/{userId} carries homeCity (EXPLORE_ARCH 4.8): the profile opened from a person card shows it. A
// "Friends only" profile seen by a non-friend stays photo, name and age: homeCity is null there.
public class TravellerHomeCityTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(bool himPrivate, string? homeCity)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, ids[0]);
        await SocialSeed.ProfileAsync(ctx, ids[1], isPrivate: himPrivate);
        await ctx.Set<UserProfile>().Where(p => p.UserId == ids[1]).ExecuteUpdateAsync(s => s.SetProperty(p => p.HomeCityName, homeCity));
        return ids;
    }

    [IntegrationFact]
    public async Task An_open_profile_returns_the_home_city()
    {
        var p = await PeopleAsync(himPrivate: false, homeCity: "Dehradun");
        await using var ctx = CreateContext();
        var dto = (await new ProfileKit(ctx).Service.TravellerAsync(p[0], p[1]))!;
        Assert.False(dto.PrivateProfile);
        Assert.Equal("Dehradun", dto.HomeCity);
    }

    [IntegrationFact]
    public async Task A_profile_without_a_home_city_returns_null()
    {
        var p = await PeopleAsync(himPrivate: false, homeCity: null);
        await using var ctx = CreateContext();
        Assert.Null((await new ProfileKit(ctx).Service.TravellerAsync(p[0], p[1]))!.HomeCity);
    }

    [IntegrationFact]
    public async Task A_friends_only_profile_hides_the_home_city_from_a_non_friend()
    {
        var p = await PeopleAsync(himPrivate: true, homeCity: "Dehradun");
        await using var ctx = CreateContext();
        var dto = (await new ProfileKit(ctx).Service.TravellerAsync(p[0], p[1]))!;
        Assert.True(dto.PrivateProfile);
        Assert.Null(dto.HomeCity);
        Assert.Null(dto.About);
    }

    [IntegrationFact]
    public async Task A_friend_and_the_owner_see_the_home_city_of_a_friends_only_profile()
    {
        var p = await PeopleAsync(himPrivate: true, homeCity: "Dehradun");
        await using (var seed = CreateContext())
            await FriendSeed.FriendsAsync(seed, p[0], [p[1]]);
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        Assert.Equal("Dehradun", (await kit.Service.TravellerAsync(p[0], p[1]))!.HomeCity);
        Assert.Equal("Dehradun", (await kit.Service.TravellerAsync(p[1], p[1]))!.HomeCity);
    }
}
