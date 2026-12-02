using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// Spec 25: the guidelines gate, every Settings control enforced by the server, and the chat security rules.
// Needs RENTNEARBY_TEST_DB; skipped without it.
public class SocialSafetyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx, bool plus = false)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, plus), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService());
    }

    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;




    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }


    private async Task<int> OutboxAsync(string prefix)
    {
        await using var ctx = CreateContext();
        return await ctx.OutboxMessages.CountAsync(o => o.Key.StartsWith(prefix));
    }

    private static string N(Guid id) => id.ToString("N");

    // ------------------------------------------------------------------ guidelines

    // ------------------------------------------------------------------ trip group chat

    // ------------------------------------------------------------------ settings: who can message



    // ------------------------------------------------------------------ settings: notifications




    // ------------------------------------------------------------------ settings: private profile and blocked people



    // ------------------------------------------------------------------ settings: saved state shows after reload

    // ------------------------------------------------------------------ chat security

    // ------------------------------------------------------------------ settings proof: links the first pass did not cover



    private static RentNearBy.Infrastructure.Services.Buddy.Be1.UserBlockService BlockService(ApplicationDbContext ctx)
        => new(ctx, [new SocialBlockParticipant(ctx)], new RentNearBy.Tests.Friends.FakeTripClosure(), new RecordingLiveHints(),
            NullLogger<RentNearBy.Infrastructure.Services.Buddy.Be1.UserBlockService>.Instance);
}
