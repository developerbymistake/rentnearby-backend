using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// Mock frame E13b (trip room faces); C8c (My Buddies row) and B6 (blocked count) left the app with the buddy feature. Needs RENTNEARBY_TEST_DB; skipped without it.
public class SocialVisualDataIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{


    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;

    private static SocialChatService Chat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    // E13b rewritten on OutingSeed / OutingJoinKit: two members join a plan through the invite link.
    [IntegrationFact]
    public async Task Trip_room_faces_put_photos_first_with_matching_initials_and_the_city_key()
    {
        await using var ctx = CreateContext();
        var kit = new RentNearBy.Tests.Outings.Join.OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var owner = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        var trip = await RentNearBy.Tests.Outings.Join.OutingJoinKit.OutingAsync(ctx, owner,
            RentNearBy.Core.Models.Outings.OutingVisibilities.InviteOnly);
        var rahul = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        var meera = await RentNearBy.Tests.Outings.Join.OutingJoinKit.SeekerAsync(ctx);
        await ctx.Users.Where(u => u.Id == rahul).ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, "Rahul"));
        await ctx.Users.Where(u => u.Id == meera).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.Name, "Meera").SetProperty(u => u.ProfilePhotoUrl, "https://example.com/meera.jpg"));
        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        foreach (var m in new[] { rahul, meera }) // batch-loop: two joins
        {
            var r = await kit.Links.RedeemAsync(m, new RentNearBy.Core.DTOs.Outings.RedeemInviteRequest
            {
                Code = code.ToString("N"), ClientRequestId = Guid.NewGuid(),
            });
            Assert.True(r.Ok, r.ErrorType);
        }

        await using var check = CreateContext();
        var room = await Chat(check).TripRoomAsync(owner, trip);
        Assert.NotNull(room?.Trip);
        Assert.Equal(new[] { "https://example.com/meera.jpg" }, room!.Trip!.PhotoUrls);
        Assert.Equal(new[] { "M", "R" }, room.Trip.MemberInitials);
        Assert.Equal(210000001L, room.Trip.CityKey);
    }
}
