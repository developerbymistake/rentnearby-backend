using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// Travel levels (spec B): completedTrips + level on GET /social/me, the traveller profile person, the public trip owner
// (post, feed, rail) and the join request requester; counters.trips = completed trips only. Needs RENTNEARBY_TEST_DB (PostGIS);
// skipped without it.
public class TravelLevelIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;



    // completedTrips is written only by TripCompletionCounter in production; the test sets the column directly.
    private async Task<Guid> SeekerAsync(int completedTrips)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"CompletedTripsCount\" = {completedTrips} WHERE \"Id\" = {id}");
        return id;
    }




}
