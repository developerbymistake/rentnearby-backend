using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using RentNearBy.Api.Middleware;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// VR3-05 (root cause of VR1-06 / VR2-10): every transaction under Services/Outings, Friends, Buddy and Social is walked, not a
// hand-written file list. A user-facing one sets lock_timeout = 1 s as its first statement (LockTimeout.SetAsync, or a
// LockTimeoutSql constant of 1 s); a lock wait then answers 429 (LockTimeout.RunAsync in the unit, else LockTimeoutMiddleware),
// never 500. Jobs and admin paths are a named allow-list with their reason.
public class LockTimeoutSourceGuardTests
{
    private static readonly string[] Folders = ["Outings", "Friends", "Buddy", "Social"];

    private const string OneSecond = "SET LOCAL lock_timeout = '1s'";

    // "<folder path under Services>::<method>" -> why it has no 1 s user lock timeout.
    internal static readonly Dictionary<string, string> AllowList = new(StringComparer.Ordinal)
    {
        ["Buddy/Be2/TripInviteExpiryJob.cs::ExpireBatchAsync"] = "job: hosted batch, no user waits on it",
        ["Buddy/Be4/SettleReminderJob.cs::RunBatchAsync"] = "job: hosted batch, takes the trip rows in contract order",
        ["Social/ProfileViewDrainJob.cs::WriteAsync"] = "job: drains the Redis view queue, no user request waits on it",
        ["Social/ProfileViewsDailyJob.cs::RunAsync"] = "job: the count nudges (views, friend requests), no user request waits on it",
        ["Outings/OutingHideService.cs::ApplyAsync"] = "admin path: hide / unhide keeps its own 3 s lock timeout",
        ["Social/SocialProfileService.cs::AdminSetIdentityAsync"] = "admin path: identity correction by the one admin",
    };

    private static readonly Regex MethodRx = new(@"^\s*(?:public|private|internal|protected)\s[^(=;]*?\b(\w+)\s*(?:<[\w\s,<>]*>)?\s*\(");
    private static readonly Regex DeclaredRx = new(@"\bLockTimeoutSql\s*=\s*""([^""]*)""");

    internal readonly record struct Transaction(string Key, int Line, string? Problem);

    // Each BeginTransactionAsync of one file: its enclosing method and what is wrong with it (null = fine).
    internal static IEnumerable<Transaction> Transactions(string relPath, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var declared = DeclaredRx.Match(text) is { Success: true } d ? d.Groups[1].Value : null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("BeginTransactionAsync(", StringComparison.Ordinal)) continue;
            var method = "?";
            for (var j = i; j >= 0; j--)
            {
                var m = MethodRx.Match(lines[j]);
                if (m.Success) { method = m.Groups[1].Value; break; }
            }
            var next = Array.FindIndex(lines, i + 1, l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && l.Trim() != "{");
            var stmt = next < 0 ? string.Empty : lines[next];
            string? problem = null;
            if (stmt.Contains("LockTimeout.SetAsync(", StringComparison.Ordinal)) problem = null;
            else if (Regex.IsMatch(stmt, @"\bOutingService\.LockTimeoutSql\b")) problem = null;
            else if (Regex.IsMatch(stmt, @"ExecuteSqlRawAsync\(\s*LockTimeoutSql\b"))
                problem = declared == OneSecond ? null : $"its LockTimeoutSql is \"{declared ?? "not declared here"}\", not 1 s";
            else problem = "no 1 s lock timeout as the first statement";
            yield return new Transaction($"{relPath}::{method}", i + 1, problem);
        }
    }

    private static List<Transaction> All()
    {
        var services = Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services");
        return Folders
            .SelectMany(f => Directory.GetFiles(Path.Combine(services, f), "*.cs", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.Ordinal)
            .SelectMany(f => Transactions(Path.GetRelativePath(services, f).Replace('\\', '/'), File.ReadAllText(f)))
            .ToList();
    }

    [Fact]
    public void Every_user_facing_transaction_of_the_four_folders_has_a_1_s_lock_timeout()
    {
        var all = All();
        Assert.True(all.Count >= 30, $"only {all.Count} transactions found");
        var bad = all.Where(t => t.Problem is not null && !AllowList.ContainsKey(t.Key))
            .Select(t => $"{t.Key} line {t.Line}: {t.Problem}").ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    [Fact]
    public void Every_allow_list_entry_names_a_real_transaction_with_a_reason()
    {
        var keys = All().Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var stale = AllowList.Keys.Where(k => !keys.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Allow-list names no transaction: " + string.Join(", ", stale));
        Assert.All(AllowList.Values, r => Assert.False(string.IsNullOrWhiteSpace(r)));
    }

    [Fact]
    public void The_shared_lock_timeout_constants_are_1_s()
    {
        Assert.Equal(OneSecond, RentNearBy.Infrastructure.Services.Outings.OutingService.LockTimeoutSql);
        Assert.Equal(OneSecond, RentNearBy.Infrastructure.Services.Outings.OutingLockReconcile.LockTimeoutSql);
    }

    [Fact]
    public void The_guard_catches_a_bare_or_3_s_transaction_and_allows_a_1_s_one()
    {
        const string bare = """
            public async Task<int> DeclineAsync(Guid me)
            {
                await PgRetry.OnceAsync(db, async c =>
                {
                    await using var tx = await db.Database.BeginTransactionAsync(c);
                    await tx.CommitAsync(c);
            """;
        const string slow = """
            private const string LockTimeoutSql = "SET LOCAL lock_timeout = '3s'";
            public async Task HideAsync(Guid trip)
            {
                await using (var tx = await db.Database.BeginTransactionAsync(ct))
                {
                    await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            """;
        const string wrapped = """
            public async Task<BuddyResult<bool>> DeclineAsync(Guid me)
            {
                var r = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
                {
                    await using var tx = await db.Database.BeginTransactionAsync(c);
                    await LockTimeout.SetAsync(db, c);
            """;
        var b = Assert.Single(Transactions("Social/X.cs", bare));
        Assert.Equal("Social/X.cs::DeclineAsync", b.Key);
        Assert.NotNull(b.Problem);
        Assert.NotNull(Assert.Single(Transactions("Outings/Y.cs", slow)).Problem);
        Assert.Null(Assert.Single(Transactions("Social/X.cs", wrapped)).Problem);
    }

    [Fact]
    public async Task A_lock_wait_of_a_unit_answers_the_timed_out_value()
    {
        var timeout = new Npgsql.PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.LockNotAvailable);
        var answer = await LockTimeout.RunAsync<ExpenseResult<int>>(() => throw new InvalidOperationException("wrapped", timeout),
            ExpenseResult<int>.Fail(BuddyErrorTypes.TooManyRequests));
        Assert.Equal(BuddyErrorTypes.TooManyRequests, answer.Error);
        Assert.Equal(429, BuddyErrorTypes.StatusOf(answer.Error!));
    }

    [Fact]
    public void A_429_without_its_own_wait_gets_retry_after_2_and_a_set_wait_is_kept()
    {
        var bare = new DefaultHttpContext().Response;
        bare.StatusCode = StatusCodes.Status429TooManyRequests;
        LockTimeoutMiddleware.DefaultRetryAfter(bare);
        Assert.Equal("2", bare.Headers.RetryAfter.ToString());

        var limited = new DefaultHttpContext().Response;
        limited.StatusCode = StatusCodes.Status429TooManyRequests;
        limited.Headers.RetryAfter = "60";
        LockTimeoutMiddleware.DefaultRetryAfter(limited);
        Assert.Equal("60", limited.Headers.RetryAfter.ToString());

        var ok = new DefaultHttpContext().Response;
        LockTimeoutMiddleware.DefaultRetryAfter(ok);
        Assert.False(ok.Headers.ContainsKey("Retry-After"));

        var capped = new DefaultHttpContext();
        capped.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        capped.Items[LockTimeoutMiddleware.NoDefaultRetryKey] = true;
        LockTimeoutMiddleware.DefaultRetryAfter(capped.Response);
        Assert.False(capped.Response.Headers.ContainsKey("Retry-After"));
    }
}
