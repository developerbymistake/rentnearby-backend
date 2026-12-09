using System.Text.Json;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// GET /social/travellers/{userId} (RC-8 / RC-9): photo, name, age, About, Interests, Skills, friend state, Plus. No count,
// level, mutuals, plans or similar people. A "Friends only" profile seen by a non-friend: photo, name, age and the flag.
public class OtherProfileShapeTests
{
    private static readonly string[] Allowed =
        ["UserId", "Name", "PhotoUrl", "Initial", "Age", "Plus", "Friend", "PrivateProfile", "Verified", "Photos", "Username", "About", "Interests", "Skills", "Languages", "HomeCity"];

    [Fact]
    public void Photos_are_visible_to_everyone_even_on_a_private_profile()
    {
        string[] urls = ["https://x/a.jpg", "https://x/b.jpg", "https://x/c.jpg"];
        var photos = RentNearBy.Infrastructure.Services.Social.SocialProfileService.VisiblePhotos(urls);
        Assert.Equal(3, photos.Count);
        Assert.Equal([1, 2, 3], photos.Select(x => x.Position));
        Assert.Empty(RentNearBy.Infrastructure.Services.Social.SocialProfileService.VisiblePhotos([]));
    }

    [Fact]
    public void Only_the_allowed_members_exist()
    {
        var names = typeof(TravellerProfileDto).GetProperties().Select(p => p.Name).ToList();
        Assert.Equal(Allowed.OrderBy(x => x), names.OrderBy(x => x));
        foreach (var banned in new[] { "Counters", "Followers", "Following", "Level", "Mutuals", "Similar", "PublicTrips", "Places", "Phone", "BirthYear" })
            Assert.DoesNotContain(banned, names);
    }

    [Fact]
    public void A_private_answer_serialises_without_about_interests_skills_or_username()
    {
        var dto = new TravellerProfileDto { Name = "Kabir", PrivateProfile = true, Friend = new() { State = FriendStates.None } };
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var gone in new[] { "\"about\"", "\"interests\"", "\"skills\"", "\"username\"" }) Assert.DoesNotContain(gone, json);
    }
}

public class FriendsOnlyProfileTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(bool himPrivate)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, 3);
        await SocialSeed.ProfileAsync(ctx, ids[0]);
        await SocialSeed.ProfileAsync(ctx, ids[1], isPrivate: himPrivate);
        await SocialSeed.ProfileAsync(ctx, ids[2]);
        return ids;
    }

    [IntegrationFact]
    public async Task Non_friend_of_a_friends_only_profile_gets_photo_name_age_and_the_flag()
    {
        var p = await PeopleAsync(himPrivate: true);
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        var dto = (await kit.Service.TravellerAsync(p[0], p[1]))!;
        Assert.True(dto.PrivateProfile);
        Assert.NotNull(dto.Age);
        Assert.Null(dto.About);
        Assert.Null(dto.Interests);
        Assert.Null(dto.Skills);
        Assert.Null(dto.Username);
        Assert.Equal(FriendStates.None, dto.Friend.State);
    }

    [IntegrationFact]
    public async Task A_friend_sees_the_whole_profile_and_the_username()
    {
        var p = await PeopleAsync(himPrivate: true);
        await using (var seed = CreateContext())
            await FriendSeed.FriendsAsync(seed, p[0], [p[1]]);
        await using var ctx = CreateContext();
        var dto = (await new ProfileKit(ctx).Service.TravellerAsync(p[0], p[1]))!;
        Assert.False(dto.PrivateProfile);
        Assert.NotNull(dto.About);
        Assert.NotNull(dto.Username);
        Assert.Equal(FriendStates.Friends, dto.Friend.State);
    }

    [IntegrationFact]
    public async Task A_read_records_one_view_never_self_and_a_block_is_404()
    {
        var p = await PeopleAsync(himPrivate: false);
        await using (var ctx = CreateContext())
        {
            var kit = new ProfileKit(ctx);
            Assert.NotNull(await kit.Service.TravellerAsync(p[0], p[1]));
            Assert.NotNull(await kit.Service.TravellerAsync(p[0], p[0]));
            Assert.Equal([(p[0], p[1])], kit.Views.Calls);
        }
        await using (var ctx = CreateContext())
        {
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = p[2], BlockedId = p[0], CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        await using (var ctx = CreateContext())
        {
            var kit = new ProfileKit(ctx);
            Assert.Null(await kit.Service.TravellerAsync(p[0], p[2]));
            Assert.Null(await kit.Service.TravellerAsync(p[2], p[0]));
            Assert.Empty(kit.Views.Calls);
        }
    }

    [IntegrationFact]
    public async Task A_pending_request_reads_requested_with_its_id()
    {
        var p = await PeopleAsync(himPrivate: false);
        await using (var seed = CreateContext())
            await FriendSeed.RequestsAsync(seed, p[0], [p[1]]);
        await using var ctx = CreateContext();
        var dto = (await new ProfileKit(ctx).Service.TravellerAsync(p[0], p[1]))!;
        Assert.Equal(FriendStates.Requested, dto.Friend.State);
        Assert.NotNull(dto.Friend.RequestId);
    }
}
