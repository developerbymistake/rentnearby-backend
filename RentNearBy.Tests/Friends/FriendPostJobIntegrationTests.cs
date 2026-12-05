using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Retention;
using RentNearBy.Infrastructure.Services.Retention.GroupB;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// Needs RENTNEARBY_TEST_DB; skipped without it.
public class FriendPostJobIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    private sealed class FailingPush : DbCommandInterceptor
    {
        public int Failed;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"OutboxMessages\"", StringComparison.Ordinal))
            {
                Failed++;
                throw new InvalidOperationException("push failed");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static FriendPostJob Job(ApplicationDbContext ctx, DateTime? utc = null)
        => new(ctx, new NoticeWriter(ctx), new FixedClock(utc ?? DateTime.UtcNow), NullLogger<FriendPostJob>.Instance);

    private async Task RunAsync()
    {
        await using var ctx = CreateContext();
        await Job(ctx).RunAsync(CancellationToken.None);
    }

    private async Task<Guid> PersonAsync(bool planUpdates = true, bool active = true, Guid? role = null, string name = "Rohan")
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1, name))[0];
        await SocialSeed.ProfileAsync(ctx, id, notifyPlanUpdates: planUpdates);
        if (!active) await ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        if (role is { } r) await ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, r));
        return id;
    }

    private async Task<Guid> CreatorAsync(params Guid[] friends)
    {
        var id = await PersonAsync(name: "Creator");
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, id, friends);
        return id;
    }

    private async Task<Guid> PostAsync(Guid owner, string visibility = OutingVisibilities.Friends, DateTime? createdAt = null,
        bool isEvent = false, Action<TripBuilder>? change = null)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        var builder = (isEvent ? TripBuilder.Event(owner, now) : TripBuilder.Plan(owner, now)).Visible(visibility).CreatedAt(createdAt ?? now);
        change?.Invoke(builder);
        var trip = builder.Build();
        ctx.Trips.Add(trip);
        await ctx.SaveChangesAsync();
        return trip.Id;
    }

    private async Task<(int Notices, int Pushes)> ToldAsync(Guid recipient, Guid creator)
    {
        await using var ctx = CreateContext();
        var notices = await ctx.Set<UserNotice>().CountAsync(n => n.UserId == recipient && n.Kind == NoticeKinds.FriendPosted && n.ActorUserId == creator);
        var prefix = $"friendnew:{creator:N}:{recipient:N}:";
        return (notices, await ctx.OutboxMessages.CountAsync(o => o.Key.StartsWith(prefix)));
    }

    private async Task<bool> MarkedAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Trips.AnyAsync(t => t.Id == trip && t.FriendsNotifiedAt != null);
    }

    [IntegrationFact]
    public async Task Public_and_friends_posts_tell_friends_only_and_invite_only_tells_nobody()
    {
        var friend = await PersonAsync();
        var stranger = await PersonAsync();
        var inactive = await PersonAsync(active: false);
        var stayOwner = await PersonAsync(role: UserRoles.StayOwnerId);
        var blockedByMe = await PersonAsync();
        var blockedMe = await PersonAsync();
        var privateOnly = await PersonAsync();
        var creator = await CreatorAsync(friend, inactive, stayOwner, blockedByMe, blockedMe);
        var publicCreator = await CreatorAsync(friend);
        var inviteCreator = await CreatorAsync(privateOnly);
        await using (var ctx = CreateContext())
        {
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = creator, BlockedId = blockedByMe, CreatedAt = DateTime.UtcNow });
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blockedMe, BlockedId = creator, CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        var friendsPost = await PostAsync(creator);
        var publicPost = await PostAsync(publicCreator, OutingVisibilities.Public);
        var invitePost = await PostAsync(inviteCreator, OutingVisibilities.InviteOnly);

        await RunAsync();

        Assert.Equal((1, 1), await ToldAsync(friend, creator));
        Assert.Equal((1, 1), await ToldAsync(friend, publicCreator));
        foreach (var nobody in new[] { stranger, inactive, stayOwner, blockedByMe, blockedMe })
            Assert.Equal((0, 0), await ToldAsync(nobody, creator));
        Assert.Equal((0, 0), await ToldAsync(privateOnly, inviteCreator));
        Assert.True(await MarkedAsync(friendsPost));
        Assert.True(await MarkedAsync(publicPost));
        Assert.False(await MarkedAsync(invitePost));
        await using var check = CreateContext();
        var key = $"friendnew:{creator:N}:{friend:N}:";
        var payload = await check.OutboxMessages.Where(o => o.Key.StartsWith(key)).Select(o => o.Payload).SingleAsync();
        Assert.Contains(friendsPost.ToString(), payload);
        Assert.DoesNotContain("Nainital", payload);
    }

    [IntegrationFact]
    public async Task One_per_creator_per_ist_day_through_two_instances_and_reruns_and_again_the_next_day()
    {
        var friend = await PersonAsync();
        var creator = await CreatorAsync(friend);
        var midnight = IstTime.IstMidnightUtc(IstTime.TodayIst(DateTime.UtcNow));
        var yesterday = await PostAsync(creator, createdAt: midnight.AddSeconds(-1));
        await RunAsync();
        Assert.Equal((1, 1), await ToldAsync(friend, creator));

        var first = await PostAsync(creator, createdAt: midnight.AddSeconds(1));
        var second = await PostAsync(creator, createdAt: midnight.AddSeconds(2), isEvent: true);
        await using (var a = CreateContext())
        await using (var b = CreateContext())
            await Task.WhenAll(Job(a).RunAsync(CancellationToken.None), Job(b).RunAsync(CancellationToken.None));
        await RunAsync();

        Assert.Equal((2, 2), await ToldAsync(friend, creator));
        Assert.True(await MarkedAsync(yesterday));
        Assert.True(await MarkedAsync(first));
        Assert.True(await MarkedAsync(second));
        await using var check = CreateContext();
        Assert.Equal(2, await check.FriendPostSends.CountAsync(s => s.RecipientId == friend && s.CreatorId == creator));

        await check.Trips.Where(t => t.Id == first || t.Id == second).ExecuteUpdateAsync(s => s.SetProperty(t => t.FriendsNotifiedAt, (DateTime?)null));
        await RunAsync();
        Assert.Equal((2, 2), await ToldAsync(friend, creator));
    }

    [IntegrationFact]
    public async Task A_post_that_is_gone_before_the_run_is_marked_and_silent()
    {
        var friend = await PersonAsync();
        var posts = new List<Guid>();
        var creators = new List<Guid>();
        var now = DateTime.UtcNow;
        Action<TripBuilder>[] gone = [b => b.Completed(now), b => b.Locked(now), b => b.Hidden(now), b => b.CreatedAt(now.AddHours(-25))];
        foreach (var change in gone)
        {
            var creator = await CreatorAsync(friend);
            creators.Add(creator);
            posts.Add(await PostAsync(creator, change: change));
        }
        var inactiveCreator = await CreatorAsync(friend);
        creators.Add(inactiveCreator);
        posts.Add(await PostAsync(inactiveCreator));
        await using (var ctx = CreateContext())
            await ctx.Users.Where(u => u.Id == inactiveCreator).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));

        await RunAsync();

        foreach (var creator in creators) Assert.Equal((0, 0), await ToldAsync(friend, creator));
        foreach (var post in posts) Assert.True(await MarkedAsync(post));
    }

    [IntegrationFact]
    public async Task Members_invitees_requesters_and_friends_blocked_with_a_member_are_not_told()
    {
        var member = await PersonAsync();
        var invitee = await PersonAsync();
        var requester = await PersonAsync();
        var blockedWithMember = await PersonAsync();
        var plain = await PersonAsync();
        var otherMember = await PersonAsync();
        var creator = await CreatorAsync(member, invitee, requester, blockedWithMember, plain);
        var post = await PostAsync(creator, change: b => b.WithSeats(6, 2));
        await using (var ctx = CreateContext())
        {
            await BuddySeed.MembersAsync(ctx, post, creator, [member, otherMember]);
            await BuddySeed.MembersAsync(ctx, post, creator, [invitee], TripMemberStatuses.Invited);
            ctx.Add(OutingRows.JoinRequest(post, creator, requester));
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = otherMember, BlockedId = blockedWithMember, CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        await RunAsync();

        Assert.Equal((1, 1), await ToldAsync(plain, creator));
        foreach (var skipped in new[] { member, invitee, requester, blockedWithMember })
            Assert.Equal((0, 0), await ToldAsync(skipped, creator));
    }

    [IntegrationFact]
    public async Task Switch_off_keeps_the_bell_row_and_sends_no_push()
    {
        var quiet = await PersonAsync(planUpdates: false);
        var creator = await CreatorAsync(quiet);
        await PostAsync(creator);
        await RunAsync();
        Assert.Equal((1, 0), await ToldAsync(quiet, creator));
    }

    [IntegrationFact]
    public async Task Bell_row_names_the_spot_and_shows_nothing_once_the_reader_cannot_see_it()
    {
        var friend = await PersonAsync();
        var creator = await CreatorAsync(friend);
        var post = await PostAsync(creator, change: b => b.With(t =>
        {
            t.PlaceName = "Naina Peak";
            t.PlaceRef = "spot:naina-peak";
            t.PlaceLatitude = 29.40;
            t.PlaceLongitude = 79.44;
        }));
        await RunAsync();

        await using (var ctx = CreateContext())
        {
            var row = Assert.Single((await new NoticeReader(ctx).TabPageAsync(friend, "all", null, 20)).Items);
            Assert.Equal(("Naina Peak", "Nainital with friends", "plan"), (row.PlaceName, row.TripTitle, row.TripKind));
            Assert.Equal(post, row.TripId);
            Assert.Equal("Naina Peak", Assert.Single((await new NoticeReader(ctx).PageAsync(friend, true, null, 20)).Items).TripCity);
            await ctx.Trips.Where(t => t.Id == post).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
        }
        await using (var ctx = CreateContext())
        {
            var row = Assert.Single((await new NoticeReader(ctx).TabPageAsync(friend, "all", null, 20)).Items);
            Assert.Null(row.PlaceName);
            Assert.Null(row.TripTitle);
        }
    }

    [IntegrationFact]
    public async Task Unfriend_block_and_account_deletion_remove_the_rows()
    {
        var unfriended = await PersonAsync();
        var kept = await PersonAsync();
        var leaving = await PersonAsync();
        var creator = await CreatorAsync(unfriended, kept, leaving);
        await PostAsync(creator);
        await RunAsync();
        await using (var ctx = CreateContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            await FriendDb.DeletePairAsync(ctx, unfriended, creator, CancellationToken.None);
            await tx.CommitAsync();
        }
        Assert.Equal(0, (await ToldAsync(unfriended, creator)).Notices);
        Assert.Equal(1, (await ToldAsync(kept, creator)).Notices);

        await using (var ctx = CreateContext())
        {
            await ctx.Users.Where(u => u.Id == leaving).ExecuteDeleteAsync();
            Assert.False(await ctx.FriendPostSends.AnyAsync(s => s.RecipientId == leaving));
            Assert.False(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == leaving));
        }
    }

    [IntegrationFact]
    public async Task Unfriend_racing_the_job_leaves_no_row()
    {
        for (var round = 0; round < 10; round++)
        {
            var friend = await PersonAsync();
            var creator = await CreatorAsync(friend);
            await PostAsync(creator);
            await using var a = CreateContext();
            await using var b = CreateContext();
            var unfriend = Task.Run(async () =>
            {
                await using var tx = await b.Database.BeginTransactionAsync();
                await FriendDb.DeletePairAsync(b, friend, creator, CancellationToken.None);
                await tx.CommitAsync();
            });
            await Task.WhenAll(Job(a).RunAsync(CancellationToken.None), unfriend);
            Assert.Equal(0, (await ToldAsync(friend, creator)).Notices);
        }
    }

    [IntegrationFact]
    public async Task The_morning_digest_never_tells_a_friend_the_same_item_in_either_order()
    {
        var district = await DistrictAsync(29.38, 79.45);
        var friend = await PersonAsync();
        var stranger = await PersonAsync();
        var creator = await CreatorAsync(friend);
        await using (var ctx = CreateContext())
            await ctx.Set<UserProfile>().Where(p => p.UserId == friend || p.UserId == stranger).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.LastDistrictId, district).SetProperty(p => p.LastDistrictAt, DateTime.UtcNow)
                .SetProperty(p => p.NotifyNearbyTrips, true));
        var digestFirst = await PostAsync(creator, OutingVisibilities.Public);

        await DigestAsync();
        Assert.Equal(0, await NearbyAsync(friend, digestFirst));
        Assert.Equal(1, await NearbyAsync(stranger, digestFirst));
        await RunAsync();
        Assert.Equal((1, 1), await ToldAsync(friend, creator));

        var other = await CreatorAsync(friend);
        var jobFirst = await PostAsync(other, OutingVisibilities.Public);
        await RunAsync();
        await DigestAsync();
        Assert.Equal(0, await NearbyAsync(friend, jobFirst));
        Assert.Equal(1, await NearbyAsync(stranger, jobFirst));
    }

    [IntegrationFact]
    public async Task A_failed_chunk_leaves_nothing_behind_and_the_retry_tells_once()
    {
        var friend = await PersonAsync();
        var creator = await CreatorAsync(friend);
        var post = await PostAsync(creator);
        var failing = new FailingPush();

        await using (var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Db.ConnectionString!, o => o.UseNetTopologySuite()).AddInterceptors(failing).Options))
            await Assert.ThrowsAsync<InvalidOperationException>(() => Job(ctx).RunAsync(CancellationToken.None));

        Assert.Equal(1, failing.Failed);
        Assert.False(await MarkedAsync(post));
        Assert.Equal((0, 0), await ToldAsync(friend, creator));
        await using (var ctx = CreateContext())
            Assert.False(await ctx.FriendPostSends.AnyAsync(s => s.CreatorId == creator));

        await RunAsync();
        await RunAsync();
        Assert.True(await MarkedAsync(post));
        Assert.Equal((1, 1), await ToldAsync(friend, creator));
    }

    [IntegrationFact]
    public async Task Retention_drops_only_old_day_keys()
    {
        var friend = await PersonAsync();
        var creator = await CreatorAsync(friend);
        var post = await PostAsync(creator);
        var today = IstTime.TodayIst(DateTime.UtcNow);
        await using var ctx = CreateContext();
        foreach (var day in new[] { today.AddDays(-9), today })
            ctx.FriendPostSends.Add(new() { RecipientId = friend, CreatorId = creator, DayIst = day, TripId = post });
        await ctx.SaveChangesAsync();
        var rule = new DeclarativeRetentionRule(GroupBRetentionRules.Definitions.Single(d => d.Name == "FriendPostSends"));
        await rule.DeleteBatchAsync(new RetentionContext(ctx, DateTime.UtcNow, DateTime.UtcNow.AddDays(-7), today, today.AddDays(-7), 7), 10_000,
            CancellationToken.None);
        Assert.Equal(today, await ctx.FriendPostSends.Where(s => s.RecipientId == friend).Select(s => s.DayIst).SingleAsync());
    }

    private async Task DigestAsync()
    {
        var morning = IstTime.AtUtc(IstTime.TodayIst(DateTime.UtcNow).AddDays(1), 8);
        await using var ctx = CreateContext();
        var catalog = new PlanCatalogSnapshot([SeekerPlan(SeekerPlanSeed.FreePlanId, true), SeekerPlan(SeekerPlanSeed.PlusPlanId, false)]);
        var inputs = new SeekerPlanInputs(new FixedPlanCatalog(catalog), new FixedPaymentFeature(PaymentFeatureStates.Off()));
        await new NearbyDigestJob(ctx, new NoticeWriter(ctx), inputs, new FixedClock(morning), NullLogger<NearbyDigestJob>.Instance)
            .RunAsync(CancellationToken.None);
    }

    private static CatalogPlan SeekerPlan(Guid id, bool isDefault)
    {
        Func<string, int> value = isDefault ? SeekerPlanKeys.FreeDefault : SeekerPlanKeys.PlusDefault;
        var features = SeekerPlanKeys.All.ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode,
            isDefault ? "Free" : SeekerPlanSeed.PlusName, null, isDefault, true, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features),
            Array.Empty<CatalogPrice>(), isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    private async Task<int> NearbyAsync(Guid user, Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserNotice>().CountAsync(n => n.UserId == user && n.TripId == trip && n.Kind == NoticeKinds.NearbyPosted);
    }

    private async Task<Guid> DistrictAsync(double lat, double lng)
    {
        await using var ctx = CreateContext();
        var ring = new LinearRing(
        [
            new Coordinate(lng - 0.2, lat - 0.2), new Coordinate(lng + 0.2, lat - 0.2), new Coordinate(lng + 0.2, lat + 0.2),
            new Coordinate(lng - 0.2, lat + 0.2), new Coordinate(lng - 0.2, lat - 0.2),
        ]);
        var d = new District
        {
            Id = Guid.NewGuid(), Name = "Friend " + Guid.NewGuid().ToString("N")[..8], StateName = "Test", IsActive = false,
            CreatedAt = DateTime.UtcNow, Boundary = new Polygon(ring) { SRID = 4326 },
        };
        ctx.Districts.Add(d);
        await ctx.SaveChangesAsync();
        return d.Id;
    }
}
