using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Requests;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Join;

// The services of lane BE-5 built by hand on one context, with recording hints and hub events.
public sealed class OutingJoinKit
{
    public OutingJoinKit(ApplicationDbContext ctx, ISeekerLimits? limits = null, IRateLimitService? limiter = null)
    {
        Ctx = ctx;
        Limits = limits ?? SocialTestSeams.Limits(4);
        Limiter = limiter ?? new InMemoryRateLimitService();
        Notices = new NoticeWriter(ctx);
        AfterCommit = new SocialAfterCommit(ctx, Realtime, Hints, Notices);
        Chat = new TripGroupChat(ctx, AfterCommit);
        Seats = new OutingSeats(ctx);
        var payment = new FriendPayment(false);
        Cards = new OutingReader(ctx, Limits, new ConfigurationBuilder().Build(), TimeProvider.System);
        Joins = new OutingJoinService(ctx, Limits, Notices, Hints, Chat, Seats, AfterCommit, Limiter, payment, TimeProvider.System,
            NullLogger<OutingJoinService>.Instance);
        Links = new OutingInviteLinkService(ctx, Notices, Chat, Seats, AfterCommit, Limiter, Cards, Limits, TimeProvider.System,
            NullLogger<OutingInviteLinkService>.Instance);
        Invites = new TripInviteService(ctx, Notices, Hints, TimeProvider.System, NullLogger<TripInviteService>.Instance, Chat, Seats,
            AfterCommit, payment, Cards);
        Members = new TripMemberService(ctx, new OutingAccessGate(ctx), Seats, new OutingNotices(ctx), new FriendRelationReader(ctx),
            new NullTripMoneyCards(), Notices, Chat, AfterCommit, payment, Watch, TimeProvider.System, NullLogger<TripMemberService>.Instance);
        Inbox = new RequestsInboxReader(ctx, payment, TimeProvider.System);
        NoticeReader = new NoticeReader(ctx, payment, TimeProvider.System);
        ChatService = new SocialChatService(ctx, Limits, Notices, AfterCommit, TimeProvider.System, NullLogger<SocialChatService>.Instance,
            Chat, Limiter, SocialTestSeams.DirectQuota(ctx));
    }

    public ApplicationDbContext Ctx { get; }
    public ISeekerLimits Limits { get; }
    public IRateLimitService Limiter { get; }
    public RecordingLiveHints Hints { get; } = new();
    public RecordingOutingWatch Watch { get; } = new();
    public RecordingSocialRealtime Realtime { get; } = new();
    public NoticeWriter Notices { get; }
    public SocialAfterCommit AfterCommit { get; }
    public TripGroupChat Chat { get; }
    public OutingSeats Seats { get; }
    public OutingReader Cards { get; }
    public OutingJoinService Joins { get; }
    public OutingInviteLinkService Links { get; }
    public TripInviteService Invites { get; }
    public TripMemberService Members { get; }
    public RequestsInboxReader Inbox { get; }
    public NoticeReader NoticeReader { get; }
    public SocialChatService ChatService { get; }

    // A seeker with a profile (gender, guidelines accepted).
    public static async Task<Guid> SeekerAsync(ApplicationDbContext ctx, string gender = SocialGenders.Male)
    {
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, gender);
        return id;
    }

    // An outing with its chat room and the owner's member row, as the create transaction leaves it.
    public static async Task<Guid> OutingAsync(ApplicationDbContext ctx, Guid owner, string visibility = OutingVisibilities.Public,
        string joinGender = "A", short seats = 6)
    {
        var trip = await OutingSeed.PlanAsync(ctx, owner, visibility, joinGender, seats);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await new TripGroupChat(ctx, SocialTestSeams.AfterCommit(ctx)).OnOutingCreatedAsync(trip, owner);
        await tx.CommitAsync();
        return trip;
    }
}

internal static class MemoryCaches
{
    public static IMemoryCache New() => new MemoryCache(new MemoryCacheOptions());
}

public sealed class RecordingOutingWatch : RentNearBy.Core.Interfaces.Outings.IOutingWatch
{
    public List<(Guid UserId, Guid TripId)> Ended { get; } = [];

    public Task EndAsync(Guid userId, Guid tripId, CancellationToken ct = default)
    {
        Ended.Add((userId, tripId));
        return Task.CompletedTask;
    }
}
