using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Buddy.Be4;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.SeekerOnly;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Notifications;

// Owner 2026-12-02: Clear All = the caller's notifications gone in ONE bulk DELETE (no row loaded, no loop); Mark all read stays.
public class NotificationClearRulesTests
{
    private static ClaimsPrincipal User(Guid id, bool seeker = true)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
        if (seeker) claims.Add(new Claim(ClaimTypes.Role, UserRoles.Seeker));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static int Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 200;

    [Fact]
    public void Kinds_follow_the_callers_list_and_tab()
    {
        Assert.Equal(NoticeKinds.All, NoticeReader.ClearKinds(seeker: true, tab: null));
        Assert.Equal(NoticeKinds.Owner, NoticeReader.ClearKinds(seeker: false, tab: null));
        Assert.Equal(NoticeKinds.Requests, NoticeReader.ClearKinds(true, NoticeTabs.Requests));
        Assert.Equal(NoticeReader.KindsOfTab(NoticeTabs.Plans), NoticeReader.ClearKinds(true, NoticeTabs.Plans));
        Assert.Equal(NoticeReader.KindsOfTab(NoticeTabs.All), NoticeReader.ClearKinds(true, NoticeTabs.All));
        Assert.Null(NoticeReader.ClearKinds(true, "everything"));
        Assert.Null(NoticeReader.ClearKinds(true, ""));
        // A non-seeker never clears a traveller tab: his hidden traveller rows stay.
        Assert.Null(NoticeReader.ClearKinds(false, NoticeTabs.All));
        Assert.DoesNotContain(NoticeKinds.FriendRequest, NoticeReader.ClearKinds(false, null)!);
    }

    [Fact]
    public void Clear_has_its_own_small_limit()
    {
        var me = Guid.NewGuid();
        var limit = BuddyRateLimitKeys.NoticeClear(me);
        Assert.Equal(($"notice:clear:{me}", 10, TimeSpan.FromMinutes(1)), (limit.Key, limit.Max, limit.Window));
        Assert.NotEqual(BuddyRateLimitKeys.NoticeRead(me).Key, limit.Key);
    }

    [Theory]
    [InlineData("DELETE /api/v1/notifications/notices")]
    [InlineData("DELETE /api/v1/notifications")]
    [InlineData("DELETE /api/v1/notifications/all")]
    [InlineData("PUT /api/v1/notifications/read-all")]
    public void Routes_need_a_signed_in_user_like_their_siblings(string key)
    {
        var route = SeekerRouteTable.Route(key);
        Assert.NotEmpty(route.Authorize);
        Assert.False(route.AllowAnonymous);
        Assert.Contains(key, SeekerRouteTable.OpenUser);
    }

    [Fact]
    public async Task Notices_clear_refuses_before_any_delete()
    {
        var limiter = new InMemoryRateLimitService();
        var reader = new NoticeReader(null!);
        var http = new DefaultHttpContext();
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.Equal(401, Status(await NoticeHandlers.Clear(anonymous, reader, limiter, http, CancellationToken.None)));
        Assert.Equal(403, Status(await NoticeHandlers.Clear(User(Guid.NewGuid(), seeker: false), reader, limiter, http, CancellationToken.None, tab: NoticeTabs.All)));
        Assert.Equal(400, Status(await NoticeHandlers.Clear(User(Guid.NewGuid()), reader, limiter, http, CancellationToken.None, tab: "everything")));
        Assert.Equal(401, Status(await NotificationInboxHandlers.ClearNotifications(anonymous, null!, limiter, http)));
        Assert.Equal(401, Status(await NotificationInboxHandlers.ClearEverything(anonymous, null!, reader, limiter, http, CancellationToken.None)));
    }

    // G19: the whole-list clear is one call and one transaction over both stores: commit after both deletes, rollback on a throw.
    [Fact]
    public void Clear_everything_is_one_transaction_over_both_stores()
    {
        var handlers = Src("RentNearBy.Api", "Handlers", "NotificationInboxHandlers.cs");
        var all = handlers[handlers.IndexOf("public static async Task<IResult> ClearEverything(", StringComparison.Ordinal)..];
        all = all[..all.IndexOf("\n    }", StringComparison.Ordinal)];
        var limit = all.IndexOf("BuddyRateLimitKeys.NoticeClear(userId)", StringComparison.Ordinal);
        var begin = all.IndexOf("unitOfWork.BeginTransactionAsync()", StringComparison.Ordinal);
        var inbox = all.IndexOf("unitOfWork.Notifications.ClearForUserAsync(userId, seeker)", StringComparison.Ordinal);
        var stored = all.IndexOf("notices.ClearAsync(userId, kinds, unreadOnly: false, ct)", StringComparison.Ordinal);
        var commit = all.IndexOf("unitOfWork.CommitTransactionAsync()", StringComparison.Ordinal);
        var rollback = all.IndexOf("unitOfWork.RollbackTransactionAsync()", StringComparison.Ordinal);
        Assert.True(limit >= 0 && limit < begin && begin < inbox && inbox < stored && stored < commit && commit < rollback, $"{limit} {begin} {inbox} {stored} {commit} {rollback}");
        foreach (var banned in new[] { "ToListAsync", "foreach", "Remove(", "SaveChanges" }) Assert.DoesNotContain(banned, all);
        Assert.Contains("group.MapDelete(\"/all\", NotificationInboxHandlers.ClearEverything).RequireAuthorization();",
            Src("RentNearBy.Api", "Endpoints", "NotificationEndpoints.cs"));
    }

    private static string Src(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    // Bulk statements only: no row is loaded and nothing loops.
    [Fact]
    public void Clear_and_mark_all_are_single_bulk_statements()
    {
        var reader = Src("RentNearBy.Infrastructure", "Services", "Buddy", "Be4", "NoticeReader.cs");
        var clear = reader[reader.IndexOf("public Task<int> ClearAsync(", StringComparison.Ordinal)..];
        clear = clear[..clear.IndexOf("\n    }", StringComparison.Ordinal)];
        Assert.Contains("ExecuteDeleteAsync(ct)", clear);
        Assert.Contains("n.UserId == userId", clear);
        foreach (var banned in new[] { "ToListAsync", "foreach", "Remove(", "SaveChanges" }) Assert.DoesNotContain(banned, clear);
        Assert.StartsWith("UPDATE \"UserNotices\" SET \"ReadAt\" = now() WHERE \"UserId\" = @user", NoticeReader.MarkAllReadSql.Trim());

        var repo = Src("RentNearBy.Infrastructure", "Repositories", "NotificationRepository.cs");
        var inbox = repo[repo.IndexOf("public async Task<int> ClearForUserAsync(", StringComparison.Ordinal)..];
        inbox = inbox[..inbox.IndexOf("\n    }", StringComparison.Ordinal)];
        Assert.Contains("n.TargetUserId == userId", inbox);
        Assert.Contains("ExecuteDeleteAsync()", inbox);
        foreach (var banned in new[] { "ToListAsync", "foreach", "Remove(", "SaveChanges" }) Assert.DoesNotContain(banned, inbox);
    }
}

// Needs RENTNEARBY_TEST_DB; skipped without it.
public class NotificationClearIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static ClaimsPrincipal User(Guid id, bool seeker = true)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
        if (seeker) claims.Add(new Claim(ClaimTypes.Role, UserRoles.Seeker));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static int Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 200;

    private static readonly (string Kind, int Slot)[] Mixed =
    [
        (NoticeKinds.FriendRequest, 1), (NoticeKinds.JoinRequest, 2), (NoticeKinds.PlanInvite, 3),
        (NoticeKinds.PlanUpdated, 4), (NoticeKinds.JoinAccepted, 5), (NoticeKinds.ExpenseAdded, 6),
        (NoticeKinds.FestivalReminder, 7), (NoticeKinds.PlanLimitsChanged, 8),
    ];

    private static Task SeedAsync(ApplicationDbContext ctx, Guid user)
        => BuddySeed.NoticesAsync(ctx, user, Mixed.Select(m => (m.Kind, Guid.NewGuid())));

    private static Task<List<string>> KindsOfAsync(ApplicationDbContext ctx, Guid user)
        => ctx.Set<UserNotice>().AsNoTracking().Where(n => n.UserId == user).OrderBy(n => n.Kind).Select(n => n.Kind).ToListAsync();

    [IntegrationFact]
    public async Task Clear_all_deletes_only_the_callers_notices_in_one_statement()
    {
        Guid me, other;
        await using (var seed = CreateContext())
        {
            var users = await BuddySeed.UsersAsync(seed, 2);
            (me, other) = (users[0], users[1]);
            await SeedAsync(seed, me);
            await SeedAsync(seed, other);
        }
        await using var ctx = Db.CreateCountingContext(out var counter);
        var cleared = await new NoticeReader(ctx).ClearAsync(me, NoticeReader.ClearKinds(true, null)!, unreadOnly: false);

        Assert.Equal(Mixed.Length, cleared);
        Assert.Equal(1, counter.Count);
        Assert.StartsWith("DELETE FROM \"UserNotices\"", counter.Commands[0].TrimStart());
        Assert.Empty(await KindsOfAsync(ctx, me));
        Assert.Equal(Mixed.Length, (await KindsOfAsync(ctx, other)).Count);   // nobody else's row moves
        Assert.Equal(0, await new NoticeReader(ctx).ClearAsync(me, NoticeReader.ClearKinds(true, null)!, false));   // empty: still fine
    }

    [IntegrationFact]
    public async Task A_tab_clears_only_its_kinds_and_unread_keeps_the_read_rows()
    {
        await using var ctx = CreateContext();
        var users = await BuddySeed.UsersAsync(ctx, 2);
        await SeedAsync(ctx, users[0]);
        var reader = new NoticeReader(ctx);

        Assert.Equal(3, await reader.ClearAsync(users[0], NoticeReader.ClearKinds(true, NoticeTabs.Requests)!, false));
        var left = await KindsOfAsync(ctx, users[0]);
        Assert.DoesNotContain(left, k => NoticeKinds.Requests.Contains(k));
        Assert.Equal(5, left.Count);

        Assert.Equal(3, await reader.ClearAsync(users[0], NoticeReader.ClearKinds(true, NoticeTabs.Plans)!, false));
        Assert.Equal([NoticeKinds.ExpenseAdded, NoticeKinds.FestivalReminder], await KindsOfAsync(ctx, users[0]));

        await SeedAsync(ctx, users[1]);
        await ctx.Set<UserNotice>().Where(n => n.UserId == users[1] && n.Kind == NoticeKinds.PlanUpdated)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTime.UtcNow));
        Assert.Equal(Mixed.Length - 1, await reader.ClearAsync(users[1], NoticeReader.ClearKinds(true, null)!, unreadOnly: true));
        Assert.Equal([NoticeKinds.PlanUpdated], await KindsOfAsync(ctx, users[1]));
    }

    [IntegrationFact]
    public async Task A_non_seeker_clears_his_owner_kinds_and_the_hidden_traveller_rows_stay()
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SeedAsync(ctx, me);
        var cleared = await new NoticeReader(ctx).ClearAsync(me, NoticeReader.ClearKinds(seeker: false, null)!, false);
        Assert.Equal(2, cleared);
        var left = await KindsOfAsync(ctx, me);
        Assert.Equal(Mixed.Length - 2, left.Count);
        Assert.DoesNotContain(left, k => NoticeKinds.Owner.Contains(k));
    }

    [IntegrationFact]
    public async Task Handler_clears_by_the_token_user_only_and_the_eleventh_call_a_minute_is_refused()
    {
        await using var ctx = CreateContext();
        var users = await BuddySeed.UsersAsync(ctx, 2);
        await SeedAsync(ctx, users[0]);
        await SeedAsync(ctx, users[1]);
        var limiter = new InMemoryRateLimitService();
        var reader = new NoticeReader(ctx);

        var ok = await NoticeHandlers.Clear(User(users[0]), reader, limiter, new DefaultHttpContext(), CancellationToken.None, tab: NoticeTabs.Requests);
        Assert.Equal(200, Status(ok));
        Assert.Equal(Mixed.Length - 3, (await KindsOfAsync(ctx, users[0])).Count);
        Assert.Equal(Mixed.Length, (await KindsOfAsync(ctx, users[1])).Count);

        for (var i = 0; i < 9; i++) // batch-loop: the rest of the minute's ten
            Assert.Equal(200, Status(await NoticeHandlers.Clear(User(users[0]), reader, limiter, new DefaultHttpContext(), CancellationToken.None)));
        var http = new DefaultHttpContext();
        Assert.Equal(429, Status(await NoticeHandlers.Clear(User(users[0]), reader, limiter, http, CancellationToken.None)));
        Assert.True(http.Response.Headers.ContainsKey("Retry-After"));
        // The other user's limit and rows are his own.
        Assert.Equal(200, Status(await NoticeHandlers.Clear(User(users[1]), reader, limiter, new DefaultHttpContext(), CancellationToken.None)));
        Assert.Empty(await KindsOfAsync(ctx, users[1]));
    }

    private static NotificationEvent Event(Guid? target, string type) => new()
    {
        Id = Guid.NewGuid(), TargetUserId = target, Type = type, Title = "Title", Body = "Body", CreatedAt = DateTime.UtcNow,
    };

    [IntegrationFact]
    public async Task Old_inbox_clear_is_one_delete_of_the_callers_targeted_rows()
    {
        Guid me, other;
        Guid broadcast;
        await using (var seed = CreateContext())
        {
            var users = await BuddySeed.UsersAsync(seed, 2);
            (me, other) = (users[0], users[1]);
            var mine = new[] { Event(me, NotificationTypes.RoleRequestApproved), Event(me, NotificationTypes.TripOfferReceived), Event(me, NotificationTypes.StayApproved) };
            var all = Event(null, NotificationTypes.RoleRequestApproved);
            broadcast = all.Id;
            seed.NotificationEvents.AddRange(mine);
            seed.NotificationEvents.AddRange(Event(other, NotificationTypes.RoleRequestApproved), all);
            seed.NotificationReads.Add(new NotificationRead { UserId = me, NotificationId = mine[0].Id, ReadAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }
        await using var ctx = Db.CreateCountingContext(out var counter);
        var cleared = await new NotificationRepository(ctx).ClearForUserAsync(me, seeker: true);

        Assert.Equal(3, cleared);
        Assert.Equal(1, counter.Count);
        Assert.StartsWith("DELETE FROM \"NotificationEvents\"", counter.Commands[0].TrimStart());
        Assert.False(await ctx.NotificationEvents.AsNoTracking().AnyAsync(n => n.TargetUserId == me));
        Assert.False(await ctx.NotificationReads.AsNoTracking().AnyAsync(r => r.UserId == me));   // read rows go with their event
        Assert.Equal(1, await ctx.NotificationEvents.AsNoTracking().CountAsync(n => n.TargetUserId == other));
        Assert.True(await ctx.NotificationEvents.AsNoTracking().AnyAsync(n => n.Id == broadcast));
    }

    private async Task<(Guid Me, Guid Other, Guid Broadcast)> BothStoresAsync()
    {
        await using var seed = CreateContext();
        var users = await BuddySeed.UsersAsync(seed, 2);
        var all = Event(null, NotificationTypes.RoleRequestApproved);
        seed.NotificationEvents.AddRange(Event(users[0], NotificationTypes.StayApproved), Event(users[0], NotificationTypes.TripOfferReceived),
            Event(users[1], NotificationTypes.StayApproved), all);
        await seed.SaveChangesAsync();
        await SeedAsync(seed, users[0]);
        await SeedAsync(seed, users[1]);
        return (users[0], users[1], all.Id);
    }

    // G19: "All" = one call. Both stores of the caller are empty after it, in one transaction with one DELETE per store.
    [IntegrationFact]
    public async Task Clear_everything_empties_both_stores_of_the_caller_in_one_transaction()
    {
        var (me, other, broadcast) = await BothStoresAsync();
        await using var ctx = Db.CreateCountingContext(out var counter);
        var uow = new UnitOfWork(ctx);
        counter.Reset();
        var result = await NotificationInboxHandlers.ClearEverything(User(me), uow, new NoticeReader(ctx), new InMemoryRateLimitService(),
            new DefaultHttpContext(), CancellationToken.None);

        Assert.Equal(200, Status(result));
        Assert.Equal(1, counter.Commands.Count(sql => sql.TrimStart().StartsWith("DELETE FROM \"NotificationEvents\"", StringComparison.Ordinal)));
        Assert.Equal(1, counter.Commands.Count(sql => sql.TrimStart().StartsWith("DELETE FROM \"UserNotices\"", StringComparison.Ordinal)));
        Assert.DoesNotContain(counter.Commands, sql => sql.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));
        Assert.Null(ctx.Database.CurrentTransaction);
        Assert.False(await ctx.NotificationEvents.AsNoTracking().AnyAsync(n => n.TargetUserId == me));
        var tabKinds = NoticeReader.KindsOfTab(NoticeTabs.All)!;
        Assert.Equal(Mixed.Select(m => m.Kind).Where(k => !tabKinds.Contains(k)).OrderBy(k => k).ToList(), await KindsOfAsync(ctx, me));
        Assert.Equal(1, await ctx.NotificationEvents.AsNoTracking().CountAsync(n => n.TargetUserId == other));
        Assert.Equal(Mixed.Length, (await KindsOfAsync(ctx, other)).Count);
        Assert.True(await ctx.NotificationEvents.AsNoTracking().AnyAsync(n => n.Id == broadcast));
    }

    // G19: a failure after the first store was deleted leaves BOTH stores as they were (the rows the app shows again are true).
    [IntegrationFact]
    public async Task A_failure_in_the_second_store_rolls_the_first_store_back()
    {
        var (me, _, _) = await BothStoresAsync();
        await using var ctx = CreateContext();
        var uow = new UnitOfWork(ctx);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        // The inbox delete runs (it takes no token); the notices delete is cancelled: the transaction rolls back.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NotificationInboxHandlers.ClearEverything(User(me), uow, new NoticeReader(ctx),
            new InMemoryRateLimitService(), new DefaultHttpContext(), stop.Token));

        Assert.Null(ctx.Database.CurrentTransaction);
        await using var check = CreateContext();
        Assert.Equal(2, await check.NotificationEvents.AsNoTracking().CountAsync(n => n.TargetUserId == me));
        Assert.Equal(Mixed.Length, (await KindsOfAsync(check, me)).Count);
    }

    // G19: a non-seeker clears his owner list in both stores; the hidden traveller rows stay; one limit charge per call.
    [IntegrationFact]
    public async Task Clear_everything_of_a_non_seeker_keeps_the_hidden_traveller_rows_and_charges_one_limit()
    {
        var (me, _, _) = await BothStoresAsync();
        await using var ctx = CreateContext();
        var limiter = new InMemoryRateLimitService();
        var uow = new UnitOfWork(ctx);
        Assert.Equal(200, Status(await NotificationInboxHandlers.ClearEverything(User(me, seeker: false), uow, new NoticeReader(ctx), limiter,
            new DefaultHttpContext(), CancellationToken.None)));
        Assert.Equal([NotificationTypes.TripOfferReceived],
            await ctx.NotificationEvents.AsNoTracking().Where(n => n.TargetUserId == me).Select(n => n.Type).ToListAsync());
        var left = await KindsOfAsync(ctx, me);
        Assert.Equal(Mixed.Length - 2, left.Count);
        Assert.DoesNotContain(left, k => NoticeKinds.Owner.Contains(k));

        for (var i = 0; i < 9; i++) // batch-loop: the rest of the minute's ten
            Assert.Equal(200, Status(await NotificationInboxHandlers.ClearEverything(User(me), uow, new NoticeReader(ctx), limiter, new DefaultHttpContext(), CancellationToken.None)));
        var http = new DefaultHttpContext();
        Assert.Equal(429, Status(await NotificationInboxHandlers.ClearEverything(User(me), uow, new NoticeReader(ctx), limiter, http, CancellationToken.None)));
        Assert.True(http.Response.Headers.ContainsKey("Retry-After"));
    }

    [IntegrationFact]
    public async Task Old_inbox_clear_of_a_non_seeker_keeps_the_hidden_traveller_rows()
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        ctx.NotificationEvents.AddRange(Event(me, NotificationTypes.StayApproved), Event(me, NotificationTypes.TripOfferReceived));
        await ctx.SaveChangesAsync();

        Assert.Equal(1, await new NotificationRepository(ctx).ClearForUserAsync(me, seeker: false));
        var left = await ctx.NotificationEvents.AsNoTracking().Where(n => n.TargetUserId == me).Select(n => n.Type).ToListAsync();
        Assert.Equal([NotificationTypes.TripOfferReceived], left);
        Assert.Contains(NotificationTypes.TripOfferReceived, TravellerOnly.NotificationTypes);
    }

    // The WHERE of both deletes starts on an existing index: (UserId, Kind, TripId) and (TargetUserId, CreatedAt, Id).
    [IntegrationFact]
    public async Task Both_deletes_can_use_an_index_on_the_user_column()
    {
        await using var ctx = CreateContext();
        var indexes = await ctx.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename IN ('UserNotices', 'NotificationEvents')").ToListAsync();
        Assert.Contains(indexes, d => d.Contains("ux_usernotices_user_kind_trip", StringComparison.Ordinal) && d.Contains("(\"UserId\", \"Kind\", \"TripId\")", StringComparison.Ordinal));
        Assert.Contains(indexes, d => d.Contains("ix_usernotices_user_unread", StringComparison.Ordinal) && d.Contains("\"ReadAt\" IS NULL", StringComparison.Ordinal));
        Assert.Contains(indexes, d => d.Contains("\"NotificationEvents\"", StringComparison.Ordinal) && d.Contains("(\"TargetUserId\", \"CreatedAt\" DESC, \"Id\" DESC)", StringComparison.Ordinal));
    }
}
