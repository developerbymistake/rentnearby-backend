using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers.Friends;
using RentNearBy.Api.Middleware;
using RentNearBy.Api.Validators.Buddy;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Friends;

// A sliding-window stand-in for the Redis limiter that really counts: a key over its max is refused, a release gives back.
public sealed class CountingLimiter : IRateLimitService
{
    private readonly Dictionary<string, int> _held = [];
    private int _token;

    public List<string> Order { get; } = [];
    public Dictionary<string, int> Max { get; } = [];

    public int Held(string keyPrefix) => _held.Where(k => k.Key.StartsWith(keyPrefix, StringComparison.Ordinal)).Sum(k => k.Value);

    public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
    {
        Order.Add(key);
        Max[key] = maxAttempts;
        var now = _held.GetValueOrDefault(key);
        if (now + permits > maxAttempts) return Task.FromResult(new RateLimitResult(false, 0, window));
        _held[key] = now + permits;
        return Task.FromResult(new RateLimitResult(true, maxAttempts - now - permits, null, $"{permits}:{Interlocked.Increment(ref _token)}"));
    }

    public Task ReleaseAsync(string key, string token)
    {
        _held[key] = Math.Max(0, _held.GetValueOrDefault(key) - int.Parse(token.Split(':')[0]));
        return Task.CompletedTask;
    }
}

// V-SUB-02 / SEC-8: POST /friends/requests through the handler. The Redis door is an abuse brake above the plan value; the
// durable SQL count alone answers FriendDailyLimit; the attempt permit is the first thing taken.
public class FriendRequestDoorTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        await ctx.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
        return ids;
    }

    private static DefaultHttpContext Http()
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
        return http;
    }

    private async Task<(int Status, string? Type, string Json)> SendAsync(CountingLimiter limiter, Guid me, Guid to, Guid? client = null)
    {
        await using var ctx = CreateContext();
        var kit = new ProfileKit(ctx);
        var requests = new FriendRequestService(ctx, new RecordingNoticeWriter(), new RecordingLiveHints(), kit.Limits, kit.Plus,
            NullLogger<FriendRequestService>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, me.ToString())], "test"));
        var body = new SendFriendRequestBody { ToUserId = to, ClientRequestId = client ?? Guid.NewGuid(), Source = "profile" };
        var result = await FriendHandlers.SendRequest(body, new SendFriendRequestBodyValidator(), principal, requests, kit.Facts, kit.Limits,
            limiter, Http(), CancellationToken.None);
        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
        var json = JsonSerializer.Serialize((result as IValueHttpResult)?.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        var type = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error)
                   && error.ValueKind == JsonValueKind.Object
            ? error.GetProperty("type").GetString()
            : null;
        return (status, type, json);
    }

    [IntegrationFact]
    public async Task Crossing_accept_replay_and_unknown_target_never_cost_the_second_request_of_the_day()
    {
        var p = await PeopleAsync(5);
        var (me, a, b, c, d) = (p[0], p[1], p[2], p[3], p[4]);
        await using (var seed = CreateContext())
            await FriendSeed.RequestsAsync(seed, b, [me]);
        var limiter = new CountingLimiter();
        var first = Guid.NewGuid();

        Assert.Equal(201, (await SendAsync(limiter, me, a, first)).Status);
        Assert.Equal(200, (await SendAsync(limiter, me, b)).Status);
        Assert.Equal(200, (await SendAsync(limiter, me, a, first)).Status);
        Assert.Equal(404, (await SendAsync(limiter, me, Guid.NewGuid())).Status);
        Assert.Equal(201, (await SendAsync(limiter, me, c)).Status);

        var refused = await SendAsync(limiter, me, d);
        Assert.Equal(429, refused.Status);
        Assert.Equal(FriendErrorTypes.FriendDailyLimit, refused.Type);
        foreach (var member in new[] { "used", "max", "availableAt", "serverNow", "canUpgrade" }) Assert.Contains($"\"{member}\"", refused.Json);

        var door = FriendRateLimitKeys.Request(me, 2).Key;
        Assert.Equal(5, limiter.Held(door));
        Assert.True(limiter.Max[door] >= FriendLimits.RequestDoorPerDay);
        await using var check = CreateContext();
        Assert.Equal(2, await check.Set<FriendRequest>().CountAsync(r => r.FromUserId == me));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(1000)]
    public void The_door_is_clearly_above_every_plan_value(int perDay)
    {
        var door = FriendRateLimitKeys.Request(Guid.NewGuid(), perDay);
        Assert.True(door.Max >= perDay * FriendLimits.RequestDoorPerPlanValue);
        Assert.True(door.Max >= FriendLimits.RequestDoorPerDay);
        Assert.Equal(FriendLimits.DailyWindow, door.Window);
    }

    [IntegrationFact]
    public async Task The_attempt_permit_is_taken_before_any_sql_and_is_charged_once()
    {
        var p = await PeopleAsync(2);
        var limiter = new CountingLimiter();
        Assert.Equal(201, (await SendAsync(limiter, p[0], p[1])).Status);
        var attempt = OutingRateLimits.Attempt(p[0]).Key;
        Assert.Equal(attempt, limiter.Order[0]);
        Assert.Equal(1, limiter.Order.Count(k => k == attempt));
    }

    [Fact]
    public void The_handler_asks_for_the_attempt_permit_before_the_head_read()
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Support.Outings.OutingModel.Root, "RentNearBy.Api", "Handlers", "Friends", "FriendHandlers.cs"));
        var send = src[src.IndexOf("Task<IResult> SendRequest", StringComparison.Ordinal)..src.IndexOf("Task<IResult> GetRequests", StringComparison.Ordinal)];
        Assert.True(send.IndexOf("SocialHttp.AttemptAsync", StringComparison.Ordinal) < send.IndexOf("facts.HeadAsync", StringComparison.Ordinal));
        Assert.Contains("attemptTaken: true", send);
    }
}

// VR1-10: the stored FriendCount is the gate of the 500 cap.
public class FriendCapRaceTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Two_accepts_at_499_end_with_500_rows_and_a_count_of_500()
    {
        Guid a, b, c;
        List<Guid> requests;
        await using (var seed = CreateContext())
        {
            var people = await BuddySeed.UsersAsync(seed, 3);
            foreach (var id in people) await SocialSeed.ProfileAsync(seed, id);
            (a, b, c) = (people[0], people[1], people[2]);
            var crowd = await BuddySeed.UsersAsync(seed, FriendLimits.MaxFriends - 1, "Friend");
            await FriendSeed.FriendsAsync(seed, a, crowd);
            requests = await FriendSeed.RequestsAsync(seed, a, [b, c]);
        }

        async Task<string?> AcceptAsync(Guid me, Guid request)
        {
            await using var ctx = CreateContext();
            return (await new FriendKit(ctx).Requests.AcceptAsync(me, request)).ErrorType;
        }

        var results = await Task.WhenAll(AcceptAsync(b, requests[0]), AcceptAsync(c, requests[1]));
        Assert.Equal(1, results.Count(r => r is null));
        Assert.Equal(FriendErrorTypes.CannotAddNow, results.Single(r => r is not null));

        await using var check = CreateContext();
        Assert.Equal(FriendLimits.MaxFriends, await check.Set<Friendship>().CountAsync(f => f.UserId == a));
        Assert.Equal(FriendLimits.MaxFriends, await check.Set<UserProfile>().Where(p => p.UserId == a).Select(p => p.FriendCount).SingleAsync());
        var loser = results[0] is null ? c : b;
        Assert.Equal(0, await check.Set<Friendship>().CountAsync(f => f.UserId == loser));
        Assert.Equal(0, await check.Set<UserProfile>().Where(p => p.UserId == loser).Select(p => p.FriendCount).SingleAsync());
        Assert.Equal(FriendRequestStatuses.Pending,
            await check.Set<FriendRequest>().Where(r => r.FromUserId == a && r.ToUserId == loser).Select(r => r.Status).SingleAsync());
    }

    [IntegrationFact]
    public async Task The_accepter_at_the_cap_reads_FriendLimit_and_nothing_is_written()
    {
        Guid me, sender, request;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(seed, id);
            (me, sender) = (p[0], p[1]);
            await seed.Set<UserProfile>().Where(x => x.UserId == me).ExecuteUpdateAsync(s => s.SetProperty(x => x.FriendCount, FriendLimits.MaxFriends));
            request = (await FriendSeed.RequestsAsync(seed, sender, [me]))[0];
        }
        await using (var ctx = CreateContext())
            Assert.Equal(FriendErrorTypes.FriendLimit, (await new FriendKit(ctx).Requests.AcceptAsync(me, request)).ErrorType);
        await using var check = CreateContext();
        Assert.False(await check.Set<Friendship>().AnyAsync(f => f.UserId == me || f.UserId == sender));
        Assert.Equal(0, await check.Set<UserProfile>().Where(x => x.UserId == sender).Select(x => x.FriendCount).SingleAsync());
        Assert.Equal(FriendRequestStatuses.Pending, await check.Set<FriendRequest>().Where(r => r.Id == request).Select(r => r.Status).SingleAsync());
    }

    [Fact]
    public void The_counter_is_a_conditional_update_and_is_never_clamped()
    {
        Assert.Contains($"\"FriendCount\" < {FriendLimits.MaxFriends}", FriendRequestService.TakeFriendSlotSql);
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Support.Outings.OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Friends", "FriendRequestService.cs"));
        Assert.DoesNotContain("LEAST(p.\"FriendCount\"", src);
    }
}

// VR1-06: every friend and block write sets lock_timeout 1 s first; a held pair lock ends the call as 55P03 (the lock-timeout
// middleware answers 429 + Retry-After), never a hang.
public class FriendLockTimeoutTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_held_pair_lock_ends_every_friend_and_block_write_as_a_lock_timeout()
    {
        Guid a, b, request;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(seed, id);
            (a, b) = (p[0], p[1]);
            await seed.Users.Where(u => p.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTime.UtcNow.AddDays(-10)));
            request = (await FriendSeed.RequestsAsync(seed, a, [b]))[0];
        }

        await using var holder = CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BuddyLocks.LockPairAsync(holder, a, b);

        var writes = new (string Name, Func<FriendKit, Task> Run)[]
        {
            ("send", k => k.Requests.SendAsync(b, a, FriendRequestSources.Profile, Guid.NewGuid())),
            ("accept", k => k.Requests.AcceptAsync(b, request)),
            ("decline", k => k.Requests.DeclineAsync(b, request)),
            ("cancel", k => k.Requests.CancelAsync(a, request)),
            ("unfriend", k => k.Lists.RemoveAsync(a, b)),
            ("block", k => k.Blocks.BlockAsync(a, b)),
            ("unblock", k => k.Blocks.UnblockAsync(a, b)),
        };
        foreach (var (name, run) in writes)
        {
            await using var ctx = CreateContext();
            var watch = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => run(new FriendKit(ctx)));
            Assert.True(LockTimeoutMiddleware.IsLockTimeout(ex), $"{name}: {ex.GetType().Name} {ex.Message}");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{name} waited {watch.Elapsed}");
        }
    }

    [Theory]
    [InlineData("RentNearBy.Infrastructure/Services/Friends/FriendRequestService.cs", 4)]
    [InlineData("RentNearBy.Infrastructure/Services/Friends/FriendListService.cs", 1)]
    [InlineData("RentNearBy.Infrastructure/Services/Buddy/Be1/UserBlockService.cs", 2)]
    public void Every_transaction_sets_the_lock_timeout_first(string file, int transactions)
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Support.Outings.OutingModel.Root, file)).Replace("\r\n", "\n");
        var opened = src.Split("BeginTransactionAsync(c);\n").Skip(1).ToList();
        Assert.Equal(transactions, opened.Count);
        Assert.All(opened, after => Assert.StartsWith("await LockTimeout.SetAsync(db, c);", after.TrimStart()));
    }
}

// SEC-2: the blocks list never carries a username (it goes only to friends, and a block ends the friendship).
public class BlocksListShapeTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_blocked_person_who_was_a_friend_is_listed_without_his_username()
    {
        Guid me, him;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 2);
            foreach (var id in p) await SocialSeed.ProfileAsync(seed, id);
            (me, him) = (p[0], p[1]);
            await FriendSeed.FriendsAsync(seed, me, [him]);
        }
        await using var ctx = CreateContext();
        var kit = new FriendKit(ctx);
        await kit.Blocks.BlockAsync(me, him);
        var page = await kit.Lists.BlocksAsync(me, null, 20);
        var row = Assert.Single(page.Items);
        Assert.Equal(him, row.UserId);
        Assert.Null(row.Username);
        var username = await ctx.Users.Where(u => u.Id == him).Select(u => u.Username).SingleAsync();
        Assert.DoesNotContain(username!, JsonSerializer.Serialize(page));
    }

    [Fact]
    public void The_blocks_statement_does_not_read_the_username()
        => Assert.DoesNotContain("Username", FriendListService.BlocksSql);
}

// SEC-11: the profile views list leaves out a viewer who is paused or no longer a traveller.
public class ProfileViewsActiveSeekerTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task A_paused_viewer_and_a_viewer_who_changed_role_are_not_listed()
    {
        Guid me, active, paused, owner;
        await using (var seed = CreateContext())
        {
            var p = await BuddySeed.UsersAsync(seed, 4);
            foreach (var id in p) await SocialSeed.ProfileAsync(seed, id);
            (me, active, paused, owner) = (p[0], p[1], p[2], p[3]);
            await seed.Users.Where(u => u.Id == paused).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
            await seed.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, UserRoles.StayOwnerId));
            var today = IstTime.TodayIst(DateTime.UtcNow);
            foreach (var viewer in new[] { active, paused, owner })
                seed.Set<ProfileView>().Add(new ProfileView { ViewedUserId = me, ViewerUserId = viewer, ViewDate = today, CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }
        await using var ctx = CreateContext();
        var dto = await new ProfileViewReader(ctx, SocialTestSeams.Limits(10, plus: true), new PlusPlans(new FriendPayment(true))).ReadAsync(me, null);
        Assert.Equal(active, Assert.Single(dto.Items).Person!.UserId);
    }

    [Fact]
    public void The_list_uses_the_active_seeker_predicate_of_the_other_profile_route()
    {
        Assert.Contains(SocialSql.ActiveSeeker("u"), ProfileViewReader.PageSql);
        Assert.Contains(SocialSql.ActiveSeeker("u"), SocialProfileService.TravellerSql);
    }
}
