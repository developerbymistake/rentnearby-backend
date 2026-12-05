using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Infrastructure.Services.Friends;

public enum SendKind { Created, Existing, Accepted }

public sealed record SendOutcome(SendKind Kind, FriendRequestCreatedDto? Request, FriendRequestAcceptedDto? Accepted);

// Send, accept, decline, cancel (06 section 3.3). Lock order: sender -> pair -> rows. Every unit retried once on 40P01/40001
// and sets lock_timeout 1 s first: a lock wait leaves as 55P03, which the lock-timeout middleware answers 429 + Retry-After.
// The daily cap is DURABLE: counted from FriendRequests.CreatedAt inside the sender lock (any status, so send + cancel cannot farm).
// A send also holds the RECEIVER's key of the sender family (same statement, ascending), so the receiver's waiting cap
// (TheirPending, read after the locks) cannot be passed by two senders at once.
public sealed class FriendRequestService(
    ApplicationDbContext db, INoticeWriter notices, IBuddyLiveHints hints, ISeekerLimits seekerLimits, PlusPlans plusPlans,
    ILogger<FriendRequestService> logger)
{
    internal static readonly string SendStateSql = $"""
        SELECT COALESCE(me."Name", '') AS "MyName", me."CreatedAt" AS "MyCreatedAt", me."FriendRequestsHeldUntil" AS "HeldUntil",
               t."Id" AS "TargetId", COALESCE(tp."NotifyFriends", TRUE) AS "TargetNotify",
               {FriendDb.PersonColumns("t", "tp")},
               EXISTS (SELECT 1 FROM "UserBlocks" ub
                       WHERE (ub."BlockerId" = @me AND ub."BlockedId" = @to) OR (ub."BlockerId" = @to AND ub."BlockedId" = @me)) AS "Blocked",
               {FriendSql.AreFriends("@me", "@to")} AS "AreFriends",
               (SELECT count(*) FROM {FriendSql.Friendships} f WHERE f."UserId" = @me)::int AS "MyFriends",
               (SELECT count(*) FROM {FriendSql.Friendships} f WHERE f."UserId" = @to)::int AS "TheirFriends",
               w."Waiting", w."OldestWaitingEnds",
               d."Used", d."OldestUsed",
               (SELECT count(*) FROM (SELECT 1 FROM {FriendSql.FriendRequests} q
                  WHERE q."ToUserId" = @to AND q."Status" = '{FriendRequestStatuses.Pending}' AND q."ExpiresAt" > now()
                  LIMIT {FriendLimits.MaxPendingReceived}) x)::int AS "TheirPending",
               c."Id" AS "ClientId", c."ToUserId" AS "ClientTo", c."ExpiresAt" AS "ClientExpiresAt",
               r."Id" AS "ReqId", r."Status" AS "ReqStatus", r."CreatedAt" AS "ReqCreatedAt", r."ExpiresAt" AS "ReqExpiresAt", r."BlockedSender" AS "ReqBlockedSender",
               p."Id" AS "TheirPendingId", now() AS "Now"
        FROM "Users" me
        LEFT JOIN "Users" t ON t."Id" = @to AND t."IsActive" AND t."RoleId" = {TravellerOnly.SeekerRoleSql}
        LEFT JOIN "UserProfiles" tp ON tp."UserId" = t."Id"
        LEFT JOIN {FriendSql.FriendRequests} c ON c."FromUserId" = @me AND c."ClientRequestId" = @client
        LEFT JOIN LATERAL (
          SELECT count(*)::int AS "Waiting", min(x."ExpiresAt") AS "OldestWaitingEnds" FROM {FriendSql.FriendRequests} x
          WHERE x."FromUserId" = @me AND {FriendDb.SentLive("x.")} AND {FriendDb.WaitingFilter("x.")}) w ON TRUE
        LEFT JOIN LATERAL (
          SELECT count(*)::int AS "Used", min(y."CreatedAt") AS "OldestUsed" FROM (
            SELECT z."CreatedAt" FROM {FriendSql.FriendRequests} z
            WHERE z."FromUserId" = @me AND z."CreatedAt" > now() - interval '24 hours'
            ORDER BY z."CreatedAt" DESC
            LIMIT CASE WHEN me."CreatedAt" > now() - interval '{OutingLimits.NewAccountHours} hours' THEN LEAST(@max, {OutingLimits.NewAccountFriendRequests}) ELSE @max END) y) d ON TRUE
        LEFT JOIN LATERAL (
          SELECT x."Id", x."Status", x."CreatedAt", x."ExpiresAt", x."BlockedSender" FROM {FriendSql.FriendRequests} x
          WHERE x."PairLowId" = LEAST(@me, @to) AND x."PairHighId" = GREATEST(@me, @to) AND x."FromUserId" = @me
          ORDER BY x."CreatedAt" DESC LIMIT 1) r ON TRUE
        LEFT JOIN LATERAL (
          SELECT y."Id" FROM {FriendSql.FriendRequests} y
          WHERE y."PairLowId" = LEAST(@me, @to) AND y."PairHighId" = GREATEST(@me, @to) AND y."FromUserId" = @to
            AND y."Status" = '{FriendRequestStatuses.Pending}' AND y."ExpiresAt" > now()
          LIMIT 1) p ON TRUE
        WHERE me."Id" = @me
        """;

    private static readonly string ExpirePairSql = $"""
        UPDATE {FriendSql.FriendRequests} SET "Status" = '{FriendRequestStatuses.Expired}', "EndedAt" = now()
        WHERE "PairLowId" = LEAST(@me, @to) AND "PairHighId" = GREATEST(@me, @to)
          AND "Status" = '{FriendRequestStatuses.Pending}' AND "ExpiresAt" <= now()
        """;

    private static readonly string InsertSql = $"""
        INSERT INTO {FriendSql.FriendRequests} ("Id", "FromUserId", "ToUserId", "PairLowId", "PairHighId", "Status", "Source",
                                     "ClientRequestId", "CreatedAt", "ExpiresAt", "BlockedSender")
        VALUES (gen_random_uuid(), @me, @to, LEAST(@me, @to), GREATEST(@me, @to), '{FriendRequestStatuses.Pending}', @source,
                @client, now(), now() + {FriendDb.Days(FriendLimits.RequestExpiry)}, FALSE)
        ON CONFLICT DO NOTHING
        RETURNING "Id", "ExpiresAt"
        """;

    private static readonly string RequestOfSql = $"""
        SELECT "Id", "FromUserId", "ToUserId", "Status" FROM {FriendSql.FriendRequests}
        WHERE "Id" = @id AND (@asSender AND "FromUserId" = @me OR NOT @asSender AND "ToUserId" = @me)
        """;

    internal static readonly string AcceptStateSql = $"""
        SELECT r."Status", r."ExpiresAt" > now() AS "Live",
               {FriendSql.AreFriends("@me", "r.\"FromUserId\"")} AS "AreFriends",
               (SELECT count(*) FROM {FriendSql.Friendships} f WHERE f."UserId" = @me)::int AS "MyFriends",
               (SELECT count(*) FROM {FriendSql.Friendships} f WHERE f."UserId" = r."FromUserId")::int AS "TheirFriends",
               COALESCE(me."Name", '') AS "MyName", s."Id" IS NOT NULL AS "SenderOk", COALESCE(sp."NotifyFriends", TRUE) AS "SenderNotify",
               {FriendDb.PersonColumns("s", "sp")}
        FROM {FriendSql.FriendRequests} r
        JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "Users" s ON s."Id" = r."FromUserId" AND s."IsActive" AND s."RoleId" = {TravellerOnly.SeekerRoleSql}
        LEFT JOIN "UserProfiles" sp ON sp."UserId" = s."Id"
        WHERE r."Id" = @id
        """;

    internal static readonly string AcceptSql = $"""
        UPDATE {FriendSql.FriendRequests} SET "Status" = '{FriendRequestStatuses.Accepted}', "RespondedAt" = now(), "EndedAt" = now()
        WHERE "Id" = @id AND "Status" = '{FriendRequestStatuses.Pending}' AND "ExpiresAt" > now()
        """;

    // Two rows per pair; returns the sides whose row was new.
    internal static readonly string InsertFriendshipSql = $"""
        INSERT INTO {FriendSql.Friendships} ("UserId", "FriendUserId", "CreatedAt", "RequestId", "SeenAt")
        VALUES (@a, @b, now(), @id, NULL), (@b, @a, now(), @id, NULL)
        ON CONFLICT DO NOTHING
        RETURNING "UserId" AS "Value"
        """;

    // The stored counter IS the gate of the 500 cap: accepts of different pairs meet on this row, so a row that does not
    // move means the cap is reached and the accept rolls back. Never clamped, never recomputed elsewhere.
    internal static readonly string TakeFriendSlotSql = $"""
        UPDATE "UserProfiles" SET "FriendCount" = "FriendCount" + 1
        WHERE "UserId" = @user AND "FriendCount" < {FriendLimits.MaxFriends}
        """;

    private const string HasProfileSql = """SELECT 1 AS "Value" FROM "UserProfiles" WHERE "UserId" = @user""";

    private static readonly string DeclineSql = $"""
        UPDATE {FriendSql.FriendRequests} SET "Status" = '{FriendRequestStatuses.Declined}', "RespondedAt" = now(), "EndedAt" = now()
        WHERE "Id" = @id AND "Status" = '{FriendRequestStatuses.Pending}'
        """;

    private static readonly string CancelSql = $"""
        UPDATE {FriendSql.FriendRequests} SET "Status" = '{FriendRequestStatuses.Cancelled}', "EndedAt" = COALESCE("EndedAt", now())
        WHERE "Id" = @id AND {FriendDb.WaitingFilter()}
        """;

    private static readonly string StatusSql = $"""SELECT "Status" AS "Value" FROM {FriendSql.FriendRequests} WHERE "Id" = @id""";

    public async Task<BuddyResult<SendOutcome>> SendAsync(
        Guid callerId, Guid toUserId, string source, Guid clientRequestId, CancellationToken ct = default)
    {
        if (callerId == toUserId) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.SelfRequest);
        var limits = await seekerLimits.GetAsync(callerId, ct);
        var plus = await plusPlans.ParameterAsync();
        var maxRows = Math.Max(1, limits.FriendRequestsPerDay);
        var pushed = false;
        var result = await PgRetry.OnceAsync(db, async c =>
        {
            pushed = false;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockSenderAndReceiverAsync(db, callerId, toUserId, c);
            await BuddyLocks.LockPairAsync(db, callerId, toUserId, c);
            await db.Database.ExecuteSqlRawAsync(ExpirePairSql, [FriendDb.Uuid("me", callerId), FriendDb.Uuid("to", toUserId)], c);
            var s = (await db.Database.SqlQueryRaw<SendState>(SendStateSql,
                FriendDb.Uuid("me", callerId), FriendDb.Uuid("to", toUserId), FriendDb.Uuid("client", clientRequestId),
                FriendDb.Int("max", maxRows), Clone(plus)).ToListAsync(c))[0];
            var now = DateTime.SpecifyKind(s.Now, DateTimeKind.Utc);
            var today = IstTime.TodayIst(now);

            if (s.ClientId is { } replayId)
                return s.ClientTo == toUserId
                    ? BuddyResult<SendOutcome>.Success(Existing(replayId, s.ClientExpiresAt!.Value))
                    : BuddyResult<SendOutcome>.Fail(SocialErrorTypes.InvalidPlan, new { field = "clientRequestId" });
            if (s.TargetId is null || s.Blocked) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.PersonNotFound);
            if (s.HeldUntil is { } held && held > s.Now)
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendRequestsOnHold,
                    new { until = Utc(held), retryAfterSeconds = RateLimitRetry.Seconds(held, s.Now) });
            if (s.AreFriends) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.AlreadyFriends);

            var mine = s.ReqId is { } reqId
                ? new FriendRequestFacts(reqId, callerId, s.ReqStatus!, s.ReqCreatedAt!.Value, s.ReqExpiresAt!.Value, s.ReqBlockedSender ?? false)
                : null;
            if (mine is not null && FriendRules.IsWaitingForSender(mine, now))
                return BuddyResult<SendOutcome>.Success(Existing(mine.Id, mine.ExpiresAt));

            if (s.TheirPendingId is { } crossingId)
            {
                if (s.MyFriends >= FriendLimits.MaxFriends)
                    return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendLimit, new { max = FriendLimits.MaxFriends });
                if (s.TheirFriends >= FriendLimits.MaxFriends) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.CannotAddNow);
                var stop = await AcceptCoreAsync(crossingId, accepterId: callerId, senderId: toUserId, s.MyName, s.TargetNotify, c);
                if (stop == AcceptStop.MyLimit)
                    return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendLimit, new { max = FriendLimits.MaxFriends });
                if (stop != AcceptStop.None) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.CannotAddNow);
                await tx.CommitAsync(c);
                pushed = true;
                return BuddyResult<SendOutcome>.Success(new SendOutcome(SendKind.Accepted, null,
                    new FriendRequestAcceptedDto { Friend = FriendDb.Person(s, today) }));
            }

            if (FriendRules.CooldownUntil(mine, now) is { } until)
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendResendCooldown,
                    new { availableAt = Utc(until), serverNow = now, retryAfterSeconds = RateLimitRetry.Seconds(until, now) });
            var dailyMax = FriendRules.DailyMax(limits.FriendRequestsPerDay, s.MyCreatedAt, now);
            if (s.Used >= dailyMax)
            {
                var availableAt = FriendRules.DailyAvailableAt(s.Used, dailyMax, s.OldestUsed is { } o ? Utc(o) : null, now);
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendDailyLimit, new
                {
                    used = s.Used, max = dailyMax, availableAt,
                    serverNow = now, canUpgrade = limits.CanUpgrade,
                    retryAfterSeconds = availableAt is { } a ? RateLimitRetry.Seconds(a, now) : (int?)null,
                });
            }
            if (s.Waiting >= FriendLimits.MaxWaitingSent)
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendWaitingLimit, new
                {
                    waiting = s.Waiting, max = FriendLimits.MaxWaitingSent,
                    availableAt = s.OldestWaitingEnds is { } w ? Utc(w) : (DateTime?)null, serverNow = now,
                    retryAfterSeconds = s.OldestWaitingEnds is { } ends ? RateLimitRetry.Seconds(ends, now) : (int?)null,
                });
            if (s.MyFriends >= FriendLimits.MaxFriends)
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.FriendLimit, new { max = FriendLimits.MaxFriends });
            if (s.TheirFriends >= FriendLimits.MaxFriends || s.TheirPending >= FriendLimits.MaxPendingReceived)
                return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.CannotAddNow);

            var inserted = await db.Database.SqlQueryRaw<InsertedRow>(InsertSql,
                FriendDb.Uuid("me", callerId), FriendDb.Uuid("to", toUserId), FriendDb.Text("source", source),
                FriendDb.Uuid("client", clientRequestId)).ToListAsync(c);
            if (inserted.Count == 0) return BuddyResult<SendOutcome>.Fail(FriendErrorTypes.CannotAddNow);
            var row = inserted[0];

            await notices.UpsertAsync([new NoticeUpsert(toUserId, NoticeKinds.FriendRequest, NoticeKinds.NoTrip, callerId)], c);
            if (s.TargetNotify) await notices.PushAsync([FriendPushCopy.RequestReceived(toUserId, s.MyName, now)], c);
            await tx.CommitAsync(c);
            pushed = true;
            return BuddyResult<SendOutcome>.Success(new SendOutcome(SendKind.Created,
                new FriendRequestCreatedDto { RequestId = row.Id, ExpiresAt = Utc(row.ExpiresAt) }, null));
        }, ct, logger);

        if (pushed)
        {
            notices.Wake();
            var scope = result.Value?.Kind == SendKind.Accepted ? OutingLive.Friends : OutingLive.FriendRequests;
            await hints.PlanChangedAsync(null, scope, [callerId, toUserId]);
        }
        return result;
    }

    public async Task<BuddyResult<FriendAcceptDto>> AcceptAsync(Guid callerId, Guid requestId, CancellationToken ct = default)
    {
        var target = await ReadOwnAsync(requestId, callerId, asSender: false, ct);
        if (target is null) return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.RequestEnded);
        var senderId = target.FromUserId;
        var plus = await plusPlans.ParameterAsync();
        var pushed = false;
        var result = await PgRetry.OnceAsync(db, async c =>
        {
            pushed = false;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, callerId, senderId, c);
            var s = (await db.Database.SqlQueryRaw<AcceptState>(AcceptStateSql,
                FriendDb.Uuid("me", callerId), FriendDb.Uuid("id", requestId), Clone(plus)).ToListAsync(c)).FirstOrDefault();
            if (s is null) return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.RequestEnded);
            var dto = new FriendAcceptDto { Friend = FriendDb.Person(s, IstTime.TodayIst(DateTime.UtcNow)) };
            if (s.Status == FriendRequestStatuses.Accepted && s.AreFriends) return BuddyResult<FriendAcceptDto>.Success(dto);
            if (s.Status != FriendRequestStatuses.Pending || !s.Live || !s.SenderOk)
                return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.RequestEnded);
            if (s.MyFriends >= FriendLimits.MaxFriends)
                return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.FriendLimit, new { max = FriendLimits.MaxFriends });
            if (s.TheirFriends >= FriendLimits.MaxFriends) return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.CannotAddNow);
            var stop = await AcceptCoreAsync(requestId, callerId, senderId, s.MyName, s.SenderNotify, c);
            if (stop == AcceptStop.MyLimit)
                return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.FriendLimit, new { max = FriendLimits.MaxFriends });
            if (stop == AcceptStop.TheirLimit) return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.CannotAddNow);
            if (stop == AcceptStop.Ended) return BuddyResult<FriendAcceptDto>.Fail(FriendErrorTypes.RequestEnded);
            await tx.CommitAsync(c);
            pushed = true;
            return BuddyResult<FriendAcceptDto>.Success(dto);
        }, ct, logger);

        if (pushed)
        {
            notices.Wake();
            await hints.PlanChangedAsync(null, OutingLive.Friends, [callerId, senderId]);
            await hints.PlanChangedAsync(null, OutingLive.FriendRequests, [callerId]);
        }
        return result;
    }

    // true = done. A request that was never addressed to the caller answers false. The sender is never told (silent decline).
    public async Task<bool> DeclineAsync(Guid callerId, Guid requestId, CancellationToken ct = default)
    {
        var target = await ReadOwnAsync(requestId, callerId, asSender: false, ct);
        if (target is null) return false;
        if (target.Status != FriendRequestStatuses.Pending) return true;
        await PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, callerId, target.FromUserId, c);
            if (await db.Database.ExecuteSqlRawAsync(DeclineSql, [FriendDb.Uuid("id", requestId)], c) > 0)
                await FriendDb.DeleteRequestNoticesAsync(db, [callerId], c);
            await tx.CommitAsync(c);
        }, ct, logger);
        await hints.PlanChangedAsync(null, OutingLive.FriendRequests, [callerId]);
        return true;
    }

    // Withdraw. The cancelled row still counts toward the daily cap and starts the 30 day pair cooldown.
    public async Task<BuddyResult<bool>> CancelAsync(Guid callerId, Guid requestId, CancellationToken ct = default)
    {
        var target = await ReadOwnAsync(requestId, callerId, asSender: true, ct);
        if (target is null) return BuddyResult<bool>.Fail(FriendErrorTypes.RequestEnded);
        var withdrawn = false;
        var result = await PgRetry.OnceAsync(db, async c =>
        {
            withdrawn = false;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, callerId, target.ToUserId, c);
            var status = (await db.Database.SqlQueryRaw<string>(StatusSql, FriendDb.Uuid("id", requestId)).ToListAsync(c)).FirstOrDefault();
            if (status == FriendRequestStatuses.Accepted) return BuddyResult<bool>.Fail(FriendErrorTypes.AlreadyFriends);
            var open = await db.Database.ExecuteSqlRawAsync(CancelSql, [FriendDb.Uuid("id", requestId)], c) > 0 && status == FriendRequestStatuses.Pending;
            if (open) await FriendDb.DeleteRequestNoticesAsync(db, [target.ToUserId], c);
            await tx.CommitAsync(c);
            withdrawn = open;
            return BuddyResult<bool>.Success(true);
        }, ct, logger);
        await hints.PlanChangedAsync(null, OutingLive.FriendRequests, withdrawn ? [callerId, target.ToUserId] : [callerId]);
        return result;
    }

    private enum AcceptStop { None, Ended, MyLimit, TheirLimit }

    // Any answer but None: the caller returns without a commit, so the transaction rolls back (request row, friendship rows
    // and a counter that already moved).
    private async Task<AcceptStop> AcceptCoreAsync(Guid requestId, Guid accepterId, Guid senderId, string accepterName, bool senderNotify, CancellationToken ct)
    {
        if (await db.Database.ExecuteSqlRawAsync(AcceptSql, [FriendDb.Uuid("id", requestId)], ct) == 0) return AcceptStop.Ended;
        var added = await db.Database.SqlQueryRaw<Guid>(InsertFriendshipSql,
            FriendDb.Uuid("a", accepterId), FriendDb.Uuid("b", senderId), FriendDb.Uuid("id", requestId)).ToListAsync(ct);
        foreach (var user in added.Order()) // batch-loop: at most the two sides of the pair, always in the same id order (no deadlock)
            if (!await TakeFriendSlotAsync(user, ct)) return user == accepterId ? AcceptStop.MyLimit : AcceptStop.TheirLimit;
        await FriendDb.DeleteRequestNoticesAsync(db, [accepterId], ct);
        await notices.UpsertAsync([new NoticeUpsert(senderId, NoticeKinds.FriendAccepted, NoticeKinds.NoTrip, accepterId)], ct);
        if (senderNotify) await notices.PushAsync([FriendPushCopy.RequestAccepted(senderId, requestId, accepterName)], ct);
        return AcceptStop.None;
    }

    // false = the profile row is at the cap. A person with no profile row has no counter to keep.
    private async Task<bool> TakeFriendSlotAsync(Guid userId, CancellationToken ct)
    {
        if (await db.Database.ExecuteSqlRawAsync(TakeFriendSlotSql, [FriendDb.Uuid("user", userId)], ct) > 0) return true;
        return (await db.Database.SqlQueryRaw<int>(HasProfileSql, FriendDb.Uuid("user", userId)).ToListAsync(ct)).Count == 0;
    }

    private async Task<OwnRequest?> ReadOwnAsync(Guid requestId, Guid callerId, bool asSender, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<OwnRequest>(RequestOfSql, FriendDb.Uuid("id", requestId), FriendDb.Uuid("me", callerId),
            FriendDb.Bool("asSender", asSender)).ToListAsync(ct)).FirstOrDefault();

    private static SendOutcome Existing(Guid id, DateTime expiresAt)
        => new(SendKind.Existing, new FriendRequestCreatedDto { RequestId = id, ExpiresAt = Utc(expiresAt) }, null);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    // A parameter object belongs to one command; the retry builds a fresh one.
    private static NpgsqlParameter Clone(NpgsqlParameter p) => new(p.ParameterName, p.NpgsqlDbType) { Value = p.Value };

    private sealed class SendState : IPersonColumns
    {
        public string MyName { get; set; } = string.Empty;
        public DateTime MyCreatedAt { get; set; }
        public DateTime? HeldUntil { get; set; }
        public Guid? TargetId { get; set; }
        public bool TargetNotify { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
        public bool Blocked { get; set; }
        public bool AreFriends { get; set; }
        public int MyFriends { get; set; }
        public int TheirFriends { get; set; }
        public int Waiting { get; set; }
        public DateTime? OldestWaitingEnds { get; set; }
        public int Used { get; set; }
        public DateTime? OldestUsed { get; set; }
        public int TheirPending { get; set; }
        public Guid? ClientId { get; set; }
        public Guid? ClientTo { get; set; }
        public DateTime? ClientExpiresAt { get; set; }
        public Guid? ReqId { get; set; }
        public string? ReqStatus { get; set; }
        public DateTime? ReqCreatedAt { get; set; }
        public DateTime? ReqExpiresAt { get; set; }
        public bool? ReqBlockedSender { get; set; }
        public Guid? TheirPendingId { get; set; }
        public DateTime Now { get; set; }
    }

    private sealed class InsertedRow
    {
        public Guid Id { get; set; }
        public DateTime ExpiresAt { get; set; }
    }

    private sealed class OwnRequest
    {
        public Guid Id { get; set; }
        public Guid FromUserId { get; set; }
        public Guid ToUserId { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    private sealed class AcceptState : IPersonColumns
    {
        public string Status { get; set; } = string.Empty;
        public bool Live { get; set; }
        public bool AreFriends { get; set; }
        public int MyFriends { get; set; }
        public int TheirFriends { get; set; }
        public string MyName { get; set; } = string.Empty;
        public bool SenderOk { get; set; }
        public bool SenderNotify { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
    }
}
