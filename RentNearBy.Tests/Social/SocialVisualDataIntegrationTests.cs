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

// Mock frames C8c (My Buddies row), B6 (blocked count) and E13b (trip room faces). Needs RENTNEARBY_TEST_DB; skipped without it.
public class SocialVisualDataIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{


    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;

    private static SocialChatService Chat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService());
    }


}
