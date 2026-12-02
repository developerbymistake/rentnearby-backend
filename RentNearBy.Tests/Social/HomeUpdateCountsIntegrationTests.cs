using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// I-28/I-31: Home "Your updates" counts in social me (tripInvites, joinRequests) and the live hints that
// refresh them. Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class HomeUpdateCountsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;



    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        return id;
    }


    private async Task BlockAsync(Guid blocker, Guid blocked)
    {
        await using var ctx = CreateContext();
        ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocker, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
    }

    private async Task<SocialMeCountsDto> CountsAsync(Guid me)
    {
        await using var ctx = CreateContext();
        return (await Profiles(ctx).GetMeAsync(me)).Counts;
    }




}

// No database: the count and the list share one statement, and the app reads camelCase names.
public class HomeUpdateCountsShapeTests
{

    [Fact]
    public void Trip_invites_scope_name() => Assert.Equal("tripInvites", SocialLiveScopes.TripInvites);
}
