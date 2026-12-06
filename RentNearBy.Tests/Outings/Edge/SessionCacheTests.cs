using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Outings.Edge;

namespace RentNearBy.Tests.Outings.Edge;

// R-M1: sess:{sessionId} = the live role id for 60 s. Warm = one Redis GET and no SQL; a session that is not active is
// never cached; every revoke path drops the cached sessions of the user.
public class SessionCacheTests
{
    // A context whose database cannot be reached: any SQL fails the test, so "no SQL" is proven, not assumed.
    private static ApplicationDbContext UnreachableDb()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Timeout=1;Database=none;Username=none;Password=none", o => o.UseNetTopologySuite())
            .Options);

    [Fact]
    public void Key_and_ttl_are_the_contract()
    {
        var id = Guid.Parse("11111111-1111-4111-8111-111111111111");
        Assert.Equal("sess:11111111111141118111111111111111", SessionCache.Key(id));
        Assert.Equal("sessu:11111111111141118111111111111111", SessionCache.UserKey(id));
        Assert.Equal(TimeSpan.FromSeconds(60), SessionCache.Ttl);
        Assert.True(SessionCache.UserIndexSeconds > SessionCache.Ttl.TotalSeconds);
    }

    [Fact]
    public async Task A_cached_session_answers_from_redis_with_one_command_and_no_sql()
    {
        var redis = new EdgeRedis();
        var session = Guid.NewGuid();
        redis.Strings[SessionCache.Key(session)] = (UserRoles.SeekerId.ToString("N"), 60);
        await using var db = UnreachableDb();
        var cache = new SessionCache(db, new RedisGuarded(redis.Connection));

        var role = await cache.GetAsync(session, TestContext.Current.CancellationToken);

        Assert.Equal(UserRoles.SeekerId, role);
        Assert.Equal(["StringGetAsync"], redis.Log);
    }

    [Fact]
    public async Task The_inactive_check_reads_all_cached_sessions_with_one_multi_key_command_per_batch_and_no_sql()
    {
        var redis = new EdgeRedis();
        var ids = Enumerable.Range(0, SessionCache.LookupBatch + 20).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) redis.Strings[SessionCache.Key(id)] = (UserRoles.SeekerId.ToString("N"), 60);
        await using var db = UnreachableDb();

        var inactive = await new SessionCache(db, new RedisGuarded(redis.Connection)).InactiveAsync(ids, TestContext.Current.CancellationToken);

        Assert.Empty(inactive!);
        Assert.Equal(["StringGetAsync", "StringGetAsync"], redis.Log);
    }

    [Fact]
    public async Task The_inactive_check_says_nothing_when_redis_is_down_and_touches_no_database()
    {
        var redis = new EdgeRedis();
        redis.Down();
        var guard = new RedisGuarded(redis.Connection);
        await using var db = UnreachableDb();
        var cache = new SessionCache(db, guard);

        Assert.Null(await cache.InactiveAsync([Guid.NewGuid()], TestContext.Current.CancellationToken));
        Assert.True(guard.IsOpen);
        Assert.Null(await cache.InactiveAsync([Guid.NewGuid()], TestContext.Current.CancellationToken));
        Assert.Single(redis.Log);
    }

    [Fact]
    public async Task The_inactive_check_of_no_ids_does_nothing()
    {
        var redis = new EdgeRedis();
        await using var db = UnreachableDb();

        Assert.Empty((await new SessionCache(db, new RedisGuarded(redis.Connection)).InactiveAsync([], TestContext.Current.CancellationToken))!);
        Assert.Empty(redis.Log);
    }

    [Fact]
    public async Task Remove_deletes_the_session_key()
    {
        var redis = new EdgeRedis();
        var session = Guid.NewGuid();
        redis.Strings[SessionCache.Key(session)] = (UserRoles.SeekerId.ToString("N"), 60);
        await using var db = UnreachableDb();

        await new SessionCache(db, new RedisGuarded(redis.Connection)).RemoveAsync(session, TestContext.Current.CancellationToken);

        Assert.Empty(redis.Strings);
    }

    [Fact]
    public async Task Remove_user_deletes_every_cached_session_of_that_user_and_nothing_else()
    {
        var redis = new EdgeRedis();
        Guid user = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid(), other = Guid.NewGuid();
        redis.Strings[SessionCache.Key(a)] = ("x", 60);
        redis.Strings[SessionCache.Key(b)] = ("x", 60);
        redis.Strings[SessionCache.Key(other)] = ("x", 60);
        redis.Sets[SessionCache.UserKey(user)] = [a.ToString("N"), b.ToString("N")];

        await SessionCache.RemoveUserAsync(new RedisGuarded(redis.Connection), user);

        Assert.Equal([SessionCache.Key(other)], redis.Strings.Keys.ToArray());
        Assert.Empty(redis.Sets);
        Assert.Single(redis.Log);
    }

    [Fact]
    public async Task The_revoker_wrapper_drops_the_cache_then_ends_the_sockets()
    {
        var redis = new EdgeRedis();
        Guid user = Guid.NewGuid(), session = Guid.NewGuid();
        redis.Strings[SessionCache.Key(session)] = ("x", 60);
        redis.Sets[SessionCache.UserKey(user)] = [session.ToString("N")];
        var inner = new RecordingRevoker(() => redis.Strings.Count);
        var revoker = new SessionEndingRevoker(inner, new RedisGuarded(redis.Connection),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionEndingRevoker>.Instance);

        await revoker.RevokeAsync(user, "loggedOut");

        Assert.Empty(redis.Strings);
        Assert.Equal([(user, "loggedOut", 0)], inner.Calls);
    }

    [Fact]
    public async Task With_redis_down_the_wrapper_still_ends_the_sockets()
    {
        var redis = new EdgeRedis();
        redis.Down();
        var inner = new RecordingRevoker(() => 0);
        var revoker = new SessionEndingRevoker(inner, new RedisGuarded(redis.Connection),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionEndingRevoker>.Instance);

        await revoker.RevokeAsync(Guid.NewGuid(), "roleChanged");

        Assert.Single(inner.Calls);
    }

    [Fact]
    public void Every_revoke_path_goes_through_the_one_revoker_interface()
    {
        // Logout, role choice, role correction, admin role change, admin pause, account deletion (ARCH 5.1).
        (string[] File, string Needle)[] paths =
        [
            (["RentNearBy.Api", "Handlers", "AuthHandlers.cs"], "hubSessions.RevokeAsync(userId, \"loggedOut\")"),
            (["RentNearBy.Api", "Handlers", "RoleHandlers.cs"], "hubSessions.RevokeAsync(userId, \"roleChanged\")"),
            (["RentNearBy.Api", "Handlers", "AdminRoleHandlers.cs"], "revoker.RevokeAsync(user.Id, \"roleChanged\")"),
            (["RentNearBy.Api", "Handlers", "AdminHandlers.cs"], "revoker.RevokeAsync(id, \"accountPaused\")"),
            (["RentNearBy.Infrastructure", "Services", "Social", "SocialDeletionParticipant.cs"], "hubSessions.RevokeAsync(userId, \"accountDeleted\")"),
        ];
        foreach (var (file, needle) in paths)
            Assert.Contains(needle, EdgeSources.Read(file));
        Assert.Contains("WrapSessionRevoker(services)", EdgeSources.Read("RentNearBy.Api", "Extensions", "EdgeExtensions.cs"));
        Assert.Contains("GetRequiredService<ISessionCache>()", EdgeSources.Read("RentNearBy.Api", "Extensions", "AuthenticationExtensions.cs"));
    }

    private sealed class RecordingRevoker(Func<int> cachedNow) : IHubSessionRevoker
    {
        public List<(Guid User, string Reason, int CachedAtCall)> Calls { get; } = [];

        public Task RevokeAsync(Guid userId, string reason)
        {
            Calls.Add((userId, reason, cachedNow()));
            return Task.CompletedTask;
        }
    }
}

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. Written, not run on the build PC.
public class SessionCacheIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<(Guid User, Guid Session)> SeedAsync(JourneyHarness h, bool active = true)
    {
        var user = await h.AddSeekerAsync();
        var session = Guid.NewGuid();
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        ctx.Sessions.Add(new Session { Id = session, UserId = user, CreatedAt = now, ExpiresAt = now.AddDays(1), IsActive = active });
        await ctx.SaveChangesAsync();
        return (user, session);
    }

    [IntegrationFact]
    public async Task A_miss_reads_the_database_once_and_fills_the_cache_for_60_seconds()
    {
        await using var h = new JourneyHarness(Db);
        var (user, session) = await SeedAsync(h);
        var redis = new EdgeRedis();
        await using var ctx = CreateContext();
        var cache = new SessionCache(ctx, new RedisGuarded(redis.Connection));

        Assert.Equal(UserRoles.SeekerId, await cache.GetAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal((UserRoles.SeekerId.ToString("N"), 60), redis.Strings[SessionCache.Key(session)]);
        Assert.Contains(session.ToString("N"), redis.Sets[SessionCache.UserKey(user)]);
        Assert.Equal(["StringGetAsync", "ScriptEvaluateAsync"], redis.Log);
    }

    [IntegrationFact]
    public async Task A_session_that_is_not_active_is_never_cached()
    {
        await using var h = new JourneyHarness(Db);
        var (_, session) = await SeedAsync(h, active: false);
        var redis = new EdgeRedis();
        await using var ctx = CreateContext();

        Assert.Null(await new SessionCache(ctx, new RedisGuarded(redis.Connection)).GetAsync(session, TestContext.Current.CancellationToken));
        Assert.Null(await new SessionCache(ctx, new RedisGuarded(redis.Connection)).GetAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Empty(redis.Strings);
    }

    [IntegrationFact]
    public async Task After_a_revoke_the_next_check_reads_the_database_and_refuses_the_session()
    {
        await using var h = new JourneyHarness(Db);
        var (user, session) = await SeedAsync(h);
        var redis = new EdgeRedis();
        var guard = new RedisGuarded(redis.Connection);
        await using var ctx = CreateContext();
        var cache = new SessionCache(ctx, guard);
        Assert.NotNull(await cache.GetAsync(session, TestContext.Current.CancellationToken));

        await ctx.Sessions.Where(s => s.Id == session).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), TestContext.Current.CancellationToken);
        var revoker = new SessionEndingRevoker(null, guard, Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionEndingRevoker>.Instance);
        await revoker.RevokeAsync(user, "loggedOut");

        Assert.Null(await cache.GetAsync(session, TestContext.Current.CancellationToken));
    }

    [IntegrationFact]
    public async Task With_redis_down_the_database_answers_and_the_breaker_opens_once()
    {
        await using var h = new JourneyHarness(Db);
        var (_, session) = await SeedAsync(h);
        var redis = new EdgeRedis();
        redis.Down();
        var guard = new RedisGuarded(redis.Connection);
        await using var ctx = CreateContext();
        var cache = new SessionCache(ctx, guard);

        Assert.Equal(UserRoles.SeekerId, await cache.GetAsync(session, TestContext.Current.CancellationToken));
        Assert.Equal(UserRoles.SeekerId, await cache.GetAsync(session, TestContext.Current.CancellationToken));

        Assert.True(guard.IsOpen);
        Assert.Single(redis.Log);
    }

    [IntegrationFact]
    public async Task A_role_change_is_seen_after_the_revoke_dropped_the_cached_role()
    {
        await using var h = new JourneyHarness(Db);
        var (user, session) = await SeedAsync(h);
        var redis = new EdgeRedis();
        var guard = new RedisGuarded(redis.Connection);
        await using var ctx = CreateContext();
        var cache = new SessionCache(ctx, guard);
        Assert.Equal(UserRoles.SeekerId, await cache.GetAsync(session, TestContext.Current.CancellationToken));

        await ctx.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, UserRoles.StayOwnerId), TestContext.Current.CancellationToken);
        await SessionCache.RemoveUserAsync(guard, user);

        Assert.Equal(UserRoles.StayOwnerId, await cache.GetAsync(session, TestContext.Current.CancellationToken));
    }
}

internal static class EdgeSources
{
    public static string Root => RentNearBy.Tests.Support.Outings.OutingModel.Root;

    public static string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

    public static bool Exists(params string[] path) => File.Exists(Path.Combine([Root, .. path]));
}
