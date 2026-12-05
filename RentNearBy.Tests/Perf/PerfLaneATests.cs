using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Perf;

// Perf audit 2026-12-02, lane A (FIX_PLAN F-03, F-04, F-24..F-28): the parts that need no database.
public class PerfLaneATests
{
    private const string Request = "Host=db;Database=app;Username=u;Password=p;Maximum Pool Size=100;Timeout=5;Command Timeout=10";

    // ------------------------------------------------------------------ F-04 job pool command timeout

    [Fact]
    public void The_job_pool_has_its_own_120_s_command_timeout_and_the_request_string_keeps_its_own()
    {
        var job = new Npgsql.NpgsqlConnectionStringBuilder(JobDb.ConnectionStringFor(Request));
        Assert.Equal(120, JobDb.CommandTimeoutSeconds);
        Assert.Equal(120, job.CommandTimeout);
        Assert.Equal(JobDb.ApplicationName, job.ApplicationName);
        Assert.Equal(JobDb.MaxPoolSize, job.MaxPoolSize);
        Assert.Equal(5, job.Timeout);
        Assert.Equal("db", job.Host);

        var request = new Npgsql.NpgsqlConnectionStringBuilder(Request);
        Assert.Equal(10, request.CommandTimeout);
        Assert.Equal(100, request.MaxPoolSize);
    }

    // ------------------------------------------------------------------ F-03 digest statements and the job runner

    [Fact]
    public void The_digest_chunk_caps_every_outing_inside_its_lateral_and_never_ranks_all_pairs()
    {
        var sql = NearbyDigestJob.ChunkSql;
        Assert.DoesNotContain("row_number()", sql);
        var lateral = sql[sql.IndexOf("CROSS JOIN LATERAL (", StringComparison.Ordinal)..sql.IndexOf(") x)", StringComparison.Ordinal)];
        Assert.Contains($"LIMIT {PostNotifyRules.NearbyPoolPerDistrict}", lateral);
        Assert.Contains($"LIMIT {PostNotifyRules.NearbyPerPostMax}", lateral);
        Assert.Contains("ORDER BY s.dist, s.h", lateral);
        Assert.Contains("OFFSET 0", lateral);
        // The probes run on the ordered stream, after the pool read.
        var probes = lateral[lateral.IndexOf("OFFSET 0", StringComparison.Ordinal)..];
        foreach (var table in new[] { "\"Users\"", "\"UserBlocks\"", "\"UserNotices\"", "\"TripMembers\"", "\"TripJoinRequests\"" })
            Assert.Contains(table, probes);
        Assert.Contains(NearbyDigestJob.NearMeSql("s"), probes);
    }

    [Fact]
    public void The_digest_chunk_picks_a_bounded_number_of_outings_and_marks_exactly_those()
    {
        var sql = NearbyDigestJob.ChunkSql;
        Assert.Contains($"LIMIT {PostNotifyRules.NearbyPostsPerChunk}", sql);
        Assert.Contains("FOR NO KEY UPDATE OF t SKIP LOCKED", sql);
        Assert.Contains("""UPDATE "Trips" t SET "NearbyNotifiedAt" = now() FROM posts p WHERE t."Id" = p."Id" """.TrimEnd(), sql);
        Assert.Contains("unnest(@areaIds, @areaLng, @areaLat)", sql);
        Assert.DoesNotContain("ST_Centroid", sql);
        Assert.Contains("ST_Centroid", NearbyDigestJob.AreasSql);
        Assert.Contains(OutingSql.LivePublic("t"), sql);
        Assert.Contains("""ON CONFLICT ("UserId", "Kind", "TripId") DO NOTHING""", sql);
    }

    [Fact]
    public void The_digest_numbers_are_the_planned_ones()
    {
        Assert.Equal(200, PostNotifyRules.NearbyPostsPerChunk);
        Assert.Equal(2000, PostNotifyRules.NearbyPoolPerDistrict);
        Assert.Equal(5000, PostNotifyRules.NearbyPostsPerRun);
        Assert.Equal(25, NearbyDigestJob.MaxChunksPerRun);
        Assert.Equal(TimeSpan.FromSeconds(60), PostNotifyRules.DigestChunkTimeout);
        Assert.Equal(SocialLimits.NearbyPerPostMax, PostNotifyRules.NearbyPerPostMax);
        Assert.Equal(50, PostNotifyRules.NearbyPerPostMax);
    }

    [Fact]
    public void The_digest_push_counts_the_bell_rows_of_this_morning_only()
    {
        var sql = NearbyDigestJob.ToldSql;
        Assert.Contains($"k.\"Kind\" = '{NoticeKinds.NearbyPosted}'", sql);
        Assert.Contains("""k."UpdatedAt" >= @cutoff AND k."CreatedAt" >= @cutoff""", sql);
        Assert.Contains("""GROUP BY k."UserId" """.TrimEnd(), sql);
    }

    [Fact]
    public void The_digest_job_sends_its_pushes_after_the_chunk_loop_and_holds_no_long_transaction()
    {
        var text = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Social", "NearbyDigestJob.cs"));
        var run = text[text.IndexOf("public async Task<int> RunAsync", StringComparison.Ordinal)..];
        Assert.DoesNotContain("BeginTransactionAsync", run);
        var loop = run.IndexOf("SqlQueryRaw<ChunkRow>(ChunkSql", StringComparison.Ordinal);
        var told = run.IndexOf("SqlQueryRaw<ToldRow>(ToldSql", StringComparison.Ordinal);
        var push = run.IndexOf("notices.PushAsync(", StringComparison.Ordinal);
        Assert.True(loop > 0 && loop < told && told < push);
        Assert.Contains("SetCommandTimeout(PostNotifyRules.DigestChunkTimeout)", run);
    }

    private sealed class FlakyJob(TimeOnly? dailyAt, int failures) : IBuddyFeatureJob
    {
        public int Runs;

        public string Name => "flaky";

        public TimeSpan Interval => TimeSpan.FromHours(1);

        public TimeOnly? DailyAtIst => dailyAt;

        public Task<int> RunAsync(CancellationToken ct)
        {
            if (++Runs <= failures) throw new InvalidOperationException("chunk failed");
            return Task.FromResult(1);
        }
    }

    private static BuddyFeatureJobsService Runner(IBuddyFeatureJob job)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => job);
        return new BuddyFeatureJobsService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new DbLockConnectionString("Host=unused"), Options.Create(new BuddyFeatureOptions()), TimeProvider.System,
            NullLogger<BuddyFeatureJobsService>.Instance);
    }

    [Fact]
    public async Task A_failed_daily_job_does_not_mark_the_day_and_runs_again_after_ten_minutes_not_before()
    {
        var at = new TimeOnly(7, 0);
        var job = new FlakyJob(at, failures: 1);
        var runner = Runner(job);
        var day = new DateOnly(2026, 12, 3);
        var t0 = IstTime.AtUtc(day, 7, 5);

        Assert.True(runner.IsDue(job.Name, job.Interval, at, t0));
        await runner.RunOneAsync(job.Name, t0, daily: true, CancellationToken.None);
        Assert.Equal(1, job.Runs);

        Assert.False(runner.IsDue(job.Name, job.Interval, at, t0.AddMinutes(5)));
        Assert.False(runner.IsDue(job.Name, job.Interval, at, t0 + BuddyFeatureJobsService.DailyRetryAfter - TimeSpan.FromSeconds(1)));
        var t1 = t0 + BuddyFeatureJobsService.DailyRetryAfter;
        Assert.True(runner.IsDue(job.Name, job.Interval, at, t1));

        await runner.RunOneAsync(job.Name, t1, daily: true, CancellationToken.None);
        Assert.Equal(2, job.Runs);
        Assert.False(runner.IsDue(job.Name, job.Interval, at, t1.AddMinutes(30)));
        Assert.False(runner.IsDue(job.Name, job.Interval, at, IstTime.AtUtc(day, 20)));
        Assert.True(runner.IsDue(job.Name, job.Interval, at, IstTime.AtUtc(day.AddDays(1), 7, 1)));
    }

    [Fact]
    public async Task A_daily_job_that_succeeds_is_done_for_the_day_at_once()
    {
        var at = new TimeOnly(7, 0);
        var job = new FlakyJob(at, failures: 0);
        var runner = Runner(job);
        var t0 = IstTime.AtUtc(new DateOnly(2026, 12, 3), 7, 5);
        await runner.RunOneAsync(job.Name, t0, daily: true, CancellationToken.None);
        Assert.False(runner.IsDue(job.Name, job.Interval, at, t0.AddMinutes(11)));
    }

    [Fact]
    public async Task A_failed_interval_job_still_waits_its_interval()
    {
        var job = new FlakyJob(null, failures: 1);
        var runner = Runner(job);
        var t0 = new DateTime(2026, 12, 3, 4, 0, 0, DateTimeKind.Utc);
        await runner.RunOneAsync(job.Name, t0, daily: false, CancellationToken.None);
        Assert.False(runner.IsDue(job.Name, job.Interval, null, t0.AddMinutes(59)));
        Assert.True(runner.IsDue(job.Name, job.Interval, null, t0.AddMinutes(60)));
    }

    // ------------------------------------------------------------------ F-24 sent friend requests: bounded by CreatedAt

    [Fact]
    public void The_waiting_count_reads_only_the_requests_of_the_expiry_window()
    {
        var live = FriendDb.SentLive("x.");
        Assert.Equal("""x."ExpiresAt" > now() AND x."CreatedAt" > now() - interval '14 days'""", live);
        Assert.Equal(TimeSpan.FromDays(14), FriendLimits.RequestExpiry);
        foreach (var sql in new[] { FriendRequestService.SendStateSql, FriendQuotaReader.QuotaSql })
            Assert.Contains($"""WHERE x."FromUserId" = @me AND {live} AND {FriendDb.WaitingFilter("x.")}""", sql);
    }

    [Fact]
    public void The_sent_list_reads_only_the_requests_that_can_still_be_shown()
    {
        Assert.Contains("""r."ExpiresAt" > now() - interval '7 days'""", FriendListService.SentSql);
        Assert.Contains("""r."CreatedAt" > now() - interval '21 days'""", FriendListService.SentSql);
    }

    // The CreatedAt range is the same rows only while ExpiresAt = CreatedAt + RequestExpiry at the one insert.
    [Fact]
    public void A_friend_request_is_inserted_in_one_place_with_the_fixed_expiry()
    {
        var folder = Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services");
        var inserts = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("INSERT INTO {FriendSql.FriendRequests}", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f)!).ToList();
        Assert.Equal(["FriendRequestService.cs"], inserts);
        var text = File.ReadAllText(Path.Combine(folder, "Friends", "FriendRequestService.cs"));
        Assert.Contains("@client, now(), now() + {FriendDb.Days(FriendLimits.RequestExpiry)}, FALSE)", text);
        foreach (var f in Directory.GetFiles(Path.Combine(folder, "Friends"), "*.cs"))
            Assert.DoesNotContain("\"ExpiresAt\" =", File.ReadAllText(f));
    }

    // ------------------------------------------------------------------ F-25 Recommended: friends of friends

    [Fact]
    public void Friends_of_friends_never_spend_the_candidate_cap_on_the_viewer_or_his_friends()
    {
        var sql = PeopleSql.RecommendedSql;
        var fof = sql[sql.IndexOf("fof AS (", StringComparison.Ordinal)..sql.IndexOf("mine AS (", StringComparison.Ordinal)];
        Assert.Contains("WHERE x.id <> @me AND NOT EXISTS (SELECT 1 FROM myf k WHERE k.id = x.id)", fof);
        Assert.True(fof.IndexOf("WHERE x.id <> @me", StringComparison.Ordinal) < fof.IndexOf("GROUP BY x.id", StringComparison.Ordinal));
        var outp = sql[sql.IndexOf("outp AS (", StringComparison.Ordinal)..sql.IndexOf("cand AS (", StringComparison.Ordinal)];
        Assert.Contains("WHERE q.id <> @me", outp);
        Assert.True(outp.IndexOf("WHERE q.id <> @me", StringComparison.Ordinal) < outp.IndexOf($"LIMIT {OutingLimits.RecommendedOutingPeopleMax}", StringComparison.Ordinal));
        // The per-viewer rule is still applied to every candidate.
        Assert.Contains($"WHERE {PeopleSql.Discoverable("u", "p")} AND NOT {PeopleSql.Connected("u")}", sql);
    }

    // ------------------------------------------------------------------ F-26 profile view queue cap

    [Fact]
    public void The_view_queue_is_trimmed_to_its_cap_in_the_same_script_call()
    {
        Assert.Equal(200_000, ProfileViewKeys.QueueMax);
        var script = ProfileViewRecorder.Script;
        var push = script.IndexOf("redis.call('RPUSH', KEYS[2], ARGV[1])", StringComparison.Ordinal);
        var trim = script.IndexOf("redis.call('LTRIM', KEYS[2], -tonumber(ARGV[3]), -1)", StringComparison.Ordinal);
        Assert.True(push > 0 && trim > push);
        var text = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Social", "ProfileViewRecorder.cs"));
        Assert.Contains("(long)ProfileViewKeys.DedupeFor.TotalSeconds, ProfileViewKeys.QueueMax]", text);
    }

    // The real script on a real Redis: the list never grows past the cap and keeps the newest items.
    [RedisFact]
    public async Task The_view_queue_never_exceeds_the_cap_and_keeps_the_newest()
    {
        var db = RedisTestServer.Connection.GetDatabase();
        var queue = "pv:q:test:" + Guid.NewGuid().ToString("N");
        try
        {
            for (var i = 0; i < 12; i++) // batch-loop
                await db.ScriptEvaluateAsync(ProfileViewRecorder.Script,
                    [queue + ":mark:" + i, queue], ["item" + i, 60, 5]);
            Assert.Equal(5, await db.ListLengthAsync(queue));
            var kept = (await db.ListRangeAsync(queue)).Select(v => v.ToString()).ToArray();
            Assert.Equal(["item7", "item8", "item9", "item10", "item11"], kept);

            // The same mark again writes nothing.
            await db.ScriptEvaluateAsync(ProfileViewRecorder.Script, [queue + ":mark:11", queue], ["again", 60, 5]);
            Assert.DoesNotContain("again", (await db.ListRangeAsync(queue)).Select(v => v.ToString()));
        }
        finally
        {
            await db.KeyDeleteAsync(queue);
            for (var i = 0; i < 12; i++) await db.KeyDeleteAsync(queue + ":mark:" + i); // batch-loop
        }
    }

    // ------------------------------------------------------------------ F-27 feed store lock

    [Fact]
    public async Task A_throwing_page_load_leaves_no_store_lock_behind()
    {
        const string key = "pf:p:all:throw:0";
        var store = new FeedCacheTests.MemoryStore();
        var cache = new OutingFeedCache(store, new OutingMetrics(), NullLogger<OutingFeedCache>.Instance);
        var loads = 0;

        await Assert.ThrowsAnyAsync<Exception>(() => cache.GetAsync(key, true, _ =>
        {
            loads++;
            throw new InvalidOperationException("database down");
        }, CancellationToken.None));

        Assert.Equal(1, loads);
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock(key)));

        // The next reader takes the lock at once (no wait for the lock TTL) and fills the page.
        var page = await cache.GetAsync(key, true, _ => Task.FromResult(new FeedIdPage([Guid.NewGuid()], null)), CancellationToken.None);
        Assert.Single(page.Ids);
        Assert.True(store.Values.ContainsKey(key));
        Assert.False(store.Values.ContainsKey(OutingFeedKeys.Lock(key)));
    }

    // ------------------------------------------------------------------ F-28 event feed gate before the page load

    [Fact]
    public void The_event_feed_gate_is_decided_before_the_page_cache_is_read()
    {
        var text = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Outings", "OutingFeedReader.cs"));
        var feed = text[text.IndexOf("public async Task<FeedOutcome> FeedAsync", StringComparison.Ordinal)..text.IndexOf("private async Task<FeedOutcome> NewShapeAsync", StringComparison.Ordinal)];
        var gate = feed.IndexOf("if (query.Kind == OutingKinds.Event)", StringComparison.Ordinal);
        var load = feed.IndexOf("PageCardsAsync(", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < load);
        Assert.Equal(gate, feed.LastIndexOf("if (query.Kind == OutingKinds.Event)", StringComparison.Ordinal));
        var block = feed[gate..load];
        Assert.Contains("await EventAreaAsync(me", block);
        Assert.Contains("if (refused is not null) return refused;", block);

        var area = text[text.IndexOf("EventAreaAsync(Guid me, long cityKey", StringComparison.Ordinal)..text.IndexOf("private async Task<FeedOutcome> NewShapeAsync", StringComparison.Ordinal)];
        Assert.Contains("FeedOutcome.Fail(SocialErrorTypes.LocationRequired)", area);
        Assert.Contains("FeedOutcome.Plus(PlusFeatures.TravelMode, limits)", area);
        Assert.DoesNotContain("cache.GetAsync(", area);

        // The only shared page read is behind PageCardsAsync, before the overlay.
        var cards = text[text.IndexOf("> PageCardsAsync(", StringComparison.Ordinal)..];
        Assert.True(cards.IndexOf("MergedAsync(", StringComparison.Ordinal) < cards.IndexOf("OverlayRowsAsync(", StringComparison.Ordinal));
    }
}
