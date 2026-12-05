using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings.Join;

// Join requests of public outings and the one-tap join of a friend of the owner on a friends outing (ARCH J3, LANES 2.1).
// Lock order (one, everywhere): sender advisory -> pair advisory (owner, joiner) -> trip row -> IOutingSeats. Joining never uses
// a plan slot of the joiner; the requester's cap is his OPEN requests (SeekerOpenJoinRequests). Every user-facing write runs
// with lock_timeout 1 s (429, never 500).
public sealed class OutingJoinService(
    ApplicationDbContext db, ISeekerLimits seekerLimits, INoticeWriter notices, IBuddyLiveHints hints, ITripGroupChat groupChat,
    IOutingSeats seats, SocialAfterCommit afterCommit, IRateLimitService limiter, IPaymentFeatureReader payment, TimeProvider clock,
    ILogger<OutingJoinService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // The outing as the caller sees it. Read once without a lock (pre-check) and again under the trip row lock.
    private static readonly string SendStateSql = $"""
        SELECT t."OwnerUserId", t."Kind", t."Visibility", t."JoinGender", t."Seats", t."MemberCount", t."State",
               t."LockedAt", t."HiddenByAdminAt", (t."EndsAt" > now()) AS "NotEnded",
               COALESCE({ActiveSeeker("o")}, FALSE) AS "OwnerOk",
               ({ActiveSeeker("me")}) AS "MeOk",
               NOT {OutingSql.NotBlocked("t", "@me")} AS "Blocked",
               NOT {OutingSql.NoBlockWithMembers("t", "@me")} AS "BlockedWithMember",
               {FriendSql.AreFriends("t.\"OwnerUserId\"", "@me")} AS "Friend",
               mp."Gender" AS "MyGender", (mp."GenderReviewAt" IS NOT NULL) AS "GenderReview",
               COALESCE(me."Name", '') AS "MyName",
               m."Status" AS "MemberStatus", COALESCE(m."InviteExpiresAt" > now(), FALSE) AS "InviteLive",
               (SELECT count(*) FROM (SELECT 1 FROM "TripJoinRequests" w WHERE w."TripId" = t."Id"
                  AND w."Status" = '{JoinRequestStatuses.Waiting}' LIMIT {OutingLimits.PendingRequestsMax}) wl)::int AS "Pending",
               EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @me
                       AND r."Status" = '{JoinRequestStatuses.Waiting}') AS "Waiting",
               (SELECT max(r."DecidedAt") FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @me
                       AND r."Status" = '{JoinRequestStatuses.Declined}') AS "DeclinedAt"
        FROM "Trips" t
        LEFT JOIN "Users" o ON o."Id" = t."OwnerUserId"
        JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "UserProfiles" mp ON mp."UserId" = @me
        LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = @me
        WHERE t."Id" = @trip
        """;

    private const string ReplaySql = """
        SELECT r."Id", r."TripId", r."Status", r."Note" FROM "TripJoinRequests" r WHERE r."RequesterId" = @me AND r."ClientRequestId" = @client
        """;

    private static readonly string OpenCountSql = $"""
        SELECT count(*)::int AS "Value" FROM "TripJoinRequests" r WHERE r."RequesterId" = @me AND r."Status" = '{JoinRequestStatuses.Waiting}'
        """;

    internal static readonly string InsertSql = $"""
        INSERT INTO "TripJoinRequests" ("Id", "TripId", "OwnerUserId", "RequesterId", "ClientRequestId", "Note", "ViaLink", "Status", "CreatedAt")
        VALUES (gen_random_uuid(), @trip, @owner, @me, @client, @note, @viaLink, '{JoinRequestStatuses.Waiting}', now())
        ON CONFLICT DO NOTHING
        RETURNING "Id" AS "Value"
        """;

    public async Task<BuddyResult<JoinResultDto>> SendAsync(Guid me, Guid tripId, JoinRequestBody body, CancellationToken ct = default)
    {
        if (body.ClientRequestId == Guid.Empty) return Fail<JoinResultDto>(SocialErrorTypes.InvalidPlan, new { field = "clientRequestId" });
        var clean = PlainText.Clean(body.Note);
        if (!clean.Ok) return Fail<JoinResultDto>(SocialErrorTypes.TextNotAllowed, new { field = "note", reason = clean.Error });
        if (clean.Text.Length > OutingLimits.NoteMax) return Fail<JoinResultDto>(SocialErrorTypes.TextTooLong, new { field = "note", max = OutingLimits.NoteMax });
        if (clean.Masked && ContactMask.IsOnlyMarks(clean.Text))
            return Fail<JoinResultDto>(SocialErrorTypes.TextNotAllowed, new { field = "note", reason = PlainText.ReasonContact });
        var note = clean.Text.Length == 0 ? null : clean.Text;

        var replay = await ReplayAsync(me, body.ClientRequestId, ct);
        if (replay != null)
            return replay.TripId == tripId && replay.Note == note
                ? BuddyResult<JoinResultDto>.Success(Requested(replay.Id, tripId))
                : Fail<JoinResultDto>(SocialErrorTypes.InvalidPlan, new { field = "clientRequestId" });

        // Unlocked pre-check: a full or closed outing is refused before any lock or gate.
        var pre = await StateAsync(me, tripId, ct);
        if (FriendAlreadyJoined(pre, me)) return BuddyResult<JoinResultDto>.Success(Joined(tripId));
        var first = Decide(pre, me, Now);
        if (first.Error is not null) return Fail<JoinResultDto>(first.Error, first.Data);

        var gate = OutingRateLimits.JoinGate(tripId);
        if (!(await limiter.CheckAsync(gate.Key, gate.Max, gate.Window)).IsAllowed) return Fail<JoinResultDto>(SocialErrorTypes.TooManyRequests);

        var limits = first.Path == JoinPath.Request ? await seekerLimits.GetAsync(me, ct) : null;
        var owner = pre!.OwnerUserId!.Value;
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockSenderAsync(db, me, c);
            if (first.Path == JoinPath.Request)
            {
                var open = (await db.Database.SqlQueryRaw<int>(OpenCountSql, Uuid("me", me)).ToListAsync(c)).First();
                if (open >= limits!.OpenJoinRequests)
                    return Fail<JoinResultDto>(SocialErrorTypes.JoinRequestLimit, new { open, max = limits.OpenJoinRequests, canUpgrade = limits.CanUpgrade });
            }
            await BuddyLocks.LockPairAsync(db, owner, me, c);
            await BuddyLocks.LockTripAsync(db, tripId, c);
            var s = await StateAsync(me, tripId, c);
            if (FriendAlreadyJoined(s, me)) return BuddyResult<JoinResultDto>.Success(Joined(tripId));
            var d = Decide(s, me, Now);
            if (d.Error is not null) return Fail<JoinResultDto>(d.Error, d.Data);

            if (d.Path == JoinPath.Direct)
            {
                var added = await OutingMemberAdd.AddAsync(db, seats, groupChat, notices, tripId, me, owner, TripJoinedVia.Request, c);
                if (added is null) return Fail<JoinResultDto>(SocialErrorTypes.TripFull);
                await notices.UpsertAsync([new NoticeUpsert(owner, NoticeKinds.FriendJoined, tripId, me)], c);
                await notices.PushAsync([OutingPushCopy.FriendJoined(owner, tripId, me, s!.Kind, s.MyName)], c);
                await tx.CommitAsync(c);
                afterCommit.Wake();
                afterCommit.Plan(tripId, OutingLive.Members, owner, me);
                OutingSeatsFull.Hint(afterCommit, tripId, owner, added.SeatsFullClosed);
                afterCommit.Watchers(tripId, OutingLive.Page);
                return BuddyResult<JoinResultDto>.Success(Joined(tripId));
            }

            var id = (await db.Database.SqlQueryRaw<Guid>(InsertSql, Uuid("trip", tripId), Uuid("owner", owner), Uuid("me", me),
                Uuid("client", body.ClientRequestId), NullText("note", note), Bool("viaLink", false)).ToListAsync(c)).FirstOrDefault();
            if (id == Guid.Empty) return Fail<JoinResultDto>(SocialErrorTypes.AlreadyRequested);
            await notices.UpsertAsync([new NoticeUpsert(owner, NoticeKinds.JoinRequest, id, me, tripId)], c);
            List<PushSpec> pushes = [OutingPushCopy.JoinRequest(owner, tripId, s!.Kind, s.MyName, Now)];
            if (s.Pending + 1 >= OutingLimits.PendingRequestsMax) pushes.Add(OutingPushCopy.JoinRequestsFull(owner, tripId, s.Kind));
            await notices.PushAsync(pushes, c);
            await tx.CommitAsync(c);
            afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Requests, owner, me);
            afterCommit.Plan(null, OutingLive.Limits, me);
            return BuddyResult<JoinResultDto>.Success(Requested(id, tripId));
        }, ct, logger));

        if (result.Ok) await afterCommit.FlushAsync(ct);
        else if (result.ErrorType == SocialErrorTypes.AlreadyRequested && await ReplayAsync(me, body.ClientRequestId, ct) is { } raced && raced.TripId == tripId)
            return BuddyResult<JoinResultDto>.Success(Requested(raced.Id, tripId));
        return result;
    }

    private static JoinResultDto Requested(Guid requestId, Guid tripId) => new() { State = OutingJoinStates.Requested, RequestId = requestId, TripId = tripId };

    private static JoinResultDto Joined(Guid tripId) => new() { State = OutingJoinStates.Joined, TripId = tripId };

    internal enum JoinPath
    {
        None,
        Request,
        Direct,
    }

    internal sealed record Decision(string? Error, object? Data, JoinPath Path);

    // Pure: a friend join that already worked (a retry, or a parallel twin that committed first) answers joined, not 409.
    internal static bool FriendAlreadyJoined(SendState? s, Guid me)
        => s is { MemberStatus: TripMemberStatuses.Joined, Visibility: OutingVisibilities.Friends, OwnerUserId: { } owner, Blocked: false }
           && owner != me && s.State != OutingStates.Deleted;

    // Pure: the refusal of a join for the state read (or the path when it is allowed). Not visible = 404 in one shape.
    internal static Decision Decide(SendState? s, Guid me, DateTime nowUtc)
    {
        if (s is null || s.OwnerUserId is null || s.State == OutingStates.Deleted || !s.OwnerOk || !s.MeOk || s.Blocked)
            return new(SocialErrorTypes.TripNotFound, null, JoinPath.None);
        if (s.OwnerUserId == me || s.MemberStatus == TripMemberStatuses.Joined || (s.MemberStatus == TripMemberStatuses.Invited && s.InviteLive))
            return new(SocialErrorTypes.AlreadyMember, null, JoinPath.None);
        var path = s.Visibility switch
        {
            OutingVisibilities.Public => JoinPath.Request,
            OutingVisibilities.Friends when s.Friend => JoinPath.Direct,
            _ => JoinPath.None,
        };
        if (path == JoinPath.None || s.BlockedWithMember || s.HiddenByAdminAt is not null) return new(SocialErrorTypes.TripNotFound, null, JoinPath.None);
        if (s.State != OutingStates.Active || !s.NotEnded) return new(SocialErrorTypes.TripCompleted, null, JoinPath.None);
        if (s.LockedAt is not null) return new(SocialErrorTypes.OutingReadOnly, null, JoinPath.None);
        if (!OutingGenderRule.CanJoin(s.JoinGender, s.MyGender, s.GenderReview))
            return new(SocialErrorTypes.TripGenderMismatch, new { joinGender = s.JoinGender }, JoinPath.None);
        if (s.MemberStatus == TripMemberStatuses.Removed) return new(SocialErrorTypes.CannotRejoin, null, JoinPath.None);
        if (path == JoinPath.Request)
        {
            if (s.Waiting) return new(SocialErrorTypes.AlreadyRequested, null, JoinPath.None);
            if (s.DeclinedAt is { } declined && Utc(declined) + SocialLimits.AskAgainAfter > nowUtc)
            {
                var availableAt = Utc(declined) + SocialLimits.AskAgainAfter;
                return new(SocialErrorTypes.AskAgainLater, new { availableAt, retryAfterSeconds = RateLimitRetry.Seconds(availableAt, nowUtc) }, JoinPath.None);
            }
        }
        if (s.MemberCount >= s.Seats) return new(SocialErrorTypes.TripFull, null, JoinPath.None);
        if (path == JoinPath.Request && s.Pending >= OutingLimits.PendingRequestsMax) return new(SocialErrorTypes.TripRequestsFull, null, JoinPath.None);
        return new(null, null, path);
    }

    private async Task<SendState?> StateAsync(Guid me, Guid tripId, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<SendState>(SendStateSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();

    private async Task<ReplayRow?> ReplayAsync(Guid me, Guid client, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<ReplayRow>(ReplaySql, Uuid("me", me), Uuid("client", client)).ToListAsync(ct)).FirstOrDefault();

    // ------------------------------------------------------------------ cancel (requester)

    private static readonly string CancelSql = $"""
        UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Cancelled}', "EndedAt" = now()
        WHERE "TripId" = @trip AND "RequesterId" = @me AND "Status" = '{JoinRequestStatuses.Waiting}'
        RETURNING "Id", "OwnerUserId"
        """;

    // State-idempotent: nothing waiting is a success too. The owner and members read AlreadyMember; a caller who cannot see the
    // outing reads the one 404 (a gender-limited link request of a private outing may be cancelled by its requester).
    public async Task<BuddyResult<bool>> CancelMineAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var s = await StateAsync(me, tripId, ct);
        if (s is null || s.OwnerUserId is null || s.State == OutingStates.Deleted || s.Blocked) return Fail<bool>(SocialErrorTypes.TripNotFound);
        if (s.OwnerUserId == me || s.MemberStatus == TripMemberStatuses.Joined) return Fail<bool>(SocialErrorTypes.AlreadyMember);
        if (s.Visibility != OutingVisibilities.Public && !s.Waiting && !(s.Visibility == OutingVisibilities.Friends && s.Friend))
            return Fail<bool>(SocialErrorTypes.TripNotFound);
        var ended = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var gone = await db.Database.SqlQueryRaw<EndedRow>(CancelSql, Uuid("trip", tripId), Uuid("me", me)).ToListAsync(c);
            foreach (var g in gone) // batch-loop: at most one waiting request per outing and requester
                await notices.DeleteAsync(NoticeKinds.JoinRequest, g.Id, [g.OwnerUserId], c);
            await tx.CommitAsync(c);
            return BuddyResult<List<EndedRow>>.Success(gone);
        }, ct, logger));
        if (!ended.Ok) return Fail<bool>(ended.ErrorType!);
        var rows = ended.Value!;
        if (rows.Count == 0) return BuddyResult<bool>.Success(true);
        await hints.PlanChangedAsync(tripId, OutingLive.Requests, [.. rows.Select(r => r.OwnerUserId), me]);
        await hints.PlanChangedAsync(null, OutingLive.Limits, [me]);
        return BuddyResult<bool>.Success(true);
    }

    // ------------------------------------------------------------------ owner list (frames 11, 11b)

    // At most 50 Waiting rows exist per outing, so ONE page holds them all: friends first, then oldest first.
    private static readonly string ListSql = $"""
        SELECT r."Id" AS "RequestId", r."Note", r."ViaLink", r."CreatedAt",
               {FriendSql.AreFriends("r.\"RequesterId\"", "@me")} AS "IsFriend",
               {OutingPeople.Columns("u", "p")}
        FROM "TripJoinRequests" r
        JOIN "Trips" t ON t."Id" = r."TripId" AND t."OwnerUserId" = @me
        JOIN "Users" u ON u."Id" = r."RequesterId" AND {ActiveSeeker("u")}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE r."TripId" = @trip AND r."Status" = '{JoinRequestStatuses.Waiting}'
          AND NOT {BlockedEitherWay("@me", "r.\"RequesterId\"")}
        ORDER BY "IsFriend" DESC, r."CreatedAt", r."Id"
        LIMIT {OutingLimits.PendingRequestsMax}
        """;

    private static readonly string OwnsSql = $"""
        SELECT 1 AS "Value" FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
        """;

    public async Task<BuddyResult<PageDto<JoinRequestRowDto>>> ListAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<ListRow>(ListSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct);
        if (rows.Count == 0 && (await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return Fail<PageDto<JoinRequestRowDto>>(SocialErrorTypes.TripNotFound);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst(Now);
        return BuddyResult<PageDto<JoinRequestRowDto>>.Success(new PageDto<JoinRequestRowDto>
        {
            Items = rows.Select(r => new JoinRequestRowDto
            {
                RequestId = r.RequestId, Person = OutingPeople.Lite(r, today, paymentOn), IsFriend = r.IsFriend, ViaLink = r.ViaLink,
                Note = r.Note, CreatedAt = Utc(r.CreatedAt),
            }).ToList(),
            NextCursor = null,
        });
    }

    // ------------------------------------------------------------------ accept / decline (owner)

    private const string ReadRequestSql = """
        SELECT r."Id", r."TripId", r."RequesterId", r."Status", r."ViaLink" FROM "TripJoinRequests" r WHERE r."Id" = @id AND r."OwnerUserId" = @me
        """;

    private static readonly string AcceptRowSql = $"""
        UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Accepted}', "DecidedAt" = now(), "EndedAt" = now()
        WHERE "Id" = @id AND "OwnerUserId" = @me AND "Status" = '{JoinRequestStatuses.Waiting}'
        RETURNING "Id" AS "Value"
        """;

    private static readonly string AcceptCheckSql = $"""
        SELECT t."Kind", t."JoinGender", t."Seats", t."MemberCount", t."State", t."LockedAt", t."HiddenByAdminAt",
               (t."EndsAt" > now()) AS "NotEnded",
               hp."Gender" AS "HisGender", (hp."GenderReviewAt" IS NOT NULL) AS "HisReview",
               {BlockedEitherWay("@me", "@him")} AS "Blocked",
               NOT {OutingSql.NoBlockWithMembers("t", "@him")} AS "BlockedWithMember",
               ({ActiveSeeker("u")}) AS "HisOk",
               COALESCE(me."Name", '') AS "MyName",
               m."Status" AS "HisStatus"
        FROM "Trips" t
        JOIN "Users" u ON u."Id" = @him
        JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "UserProfiles" hp ON hp."UserId" = @him
        LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = @him
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me
        """;

    public async Task<BuddyResult<JoinAcceptedDto>> AcceptAsync(Guid me, Guid requestId, CancellationToken ct = default)
    {
        var req = (await db.Database.SqlQueryRaw<RequestRow>(ReadRequestSql, Uuid("id", requestId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        // Not a request of the caller's outing (another owner's, or no such id): the one 404, never a hint that it exists.
        if (req is null) return Fail<JoinAcceptedDto>(SocialErrorTypes.TripNotFound);
        if (req.Status != JoinRequestStatuses.Waiting) return Fail<JoinAcceptedDto>(SocialErrorTypes.JoinRequestGone);
        var him = req.RequesterId;
        var tripId = req.TripId;
        var via = req.ViaLink ? TripJoinedVia.Link : TripJoinedVia.Request;

        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, me, him, c);
            if (!await BuddyLocks.LockOwnedTripAsync(db, tripId, me, c)) return Fail<JoinAcceptedDto>(SocialErrorTypes.JoinRequestGone);
            var accepted = (await db.Database.SqlQueryRaw<Guid>(AcceptRowSql, Uuid("id", requestId), Uuid("me", me)).ToListAsync(c)).FirstOrDefault();
            if (accepted == Guid.Empty) return Fail<JoinAcceptedDto>(SocialErrorTypes.JoinRequestGone);

            var s = (await db.Database.SqlQueryRaw<AcceptCheck>(AcceptCheckSql, Uuid("me", me), Uuid("him", him), Uuid("trip", tripId)).ToListAsync(c)).First();
            if (s.State == OutingStates.Active && !s.NotEnded) return Fail<JoinAcceptedDto>(SocialErrorTypes.TripCompleted);
            if (OutingWriteGate.Refusal(s.State, s.LockedAt, s.HiddenByAdminAt, isOwner: true) is { } refusal)
                return refusal == SocialErrorTypes.ItemLockedByPlan
                    ? Fail<JoinAcceptedDto>(refusal, await LockedDataAsync(me, s.Kind, c))
                    : Fail<JoinAcceptedDto>(refusal);
            if (s.Blocked || s.BlockedWithMember || !s.HisOk || s.HisStatus is TripMemberStatuses.Removed or TripMemberStatuses.Joined
                || !OutingGenderRule.CanJoin(s.JoinGender, s.HisGender, s.HisReview))
                return Fail<JoinAcceptedDto>(SocialErrorTypes.CouldNotAdd);

            var added = await OutingMemberAdd.AddAsync(db, seats, groupChat, notices, tripId, him, me, via, c);
            if (added is not { } member) return Fail<JoinAcceptedDto>(SocialErrorTypes.TripFull);
            await notices.DeleteAsync(NoticeKinds.JoinRequest, requestId, [me], c);
            await notices.UpsertAsync([new NoticeUpsert(him, NoticeKinds.JoinAccepted, tripId, me)], c);
            if (via == TripJoinedVia.Link) await notices.UpsertAsync([new NoticeUpsert(me, NoticeKinds.LinkJoined, tripId, him)], c);
            await notices.PushAsync([OutingPushCopy.JoinAccepted(him, requestId, tripId, s.Kind, s.MyName)], c);
            await tx.CommitAsync(c);
            afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Members, me, him);
            afterCommit.Plan(tripId, OutingLive.Requests, me, him);
            afterCommit.Plan(null, OutingLive.Limits, him);
            OutingSeatsFull.Hint(afterCommit, tripId, me, member.SeatsFullClosed);
            afterCommit.Watchers(tripId, OutingLive.Page);
            return BuddyResult<JoinAcceptedDto>.Success(new JoinAcceptedDto
            {
                MemberId = member.MemberId, SeatsLeft = Math.Max(0, s.Seats - member.MemberCount), RoomId = member.RoomId,
            });
        }, ct, logger));
        if (result.Ok) await afterCommit.FlushAsync(ct);
        return result;
    }

    // ItemLockedByPlan data for the owner: {kind, canUpgrade, planState, lockReason}.
    private async Task<object> LockedDataAsync(Guid owner, string kind, CancellationToken ct)
        => OutingLockRules.LockedData(kind, await seekerLimits.GetAsync(owner, ct));

    private static readonly string DeclineSql = $"""
        UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Declined}', "DecidedAt" = now(), "EndedAt" = now()
        WHERE "Id" = @id AND "OwnerUserId" = @me AND "Status" = '{JoinRequestStatuses.Waiting}'
        RETURNING "Id", "TripId", "RequesterId"
        """;

    // Silent for push: the requester gets a calm notice only; he may ask again after 30 days.
    public async Task<BuddyResult<bool>> DeclineAsync(Guid me, Guid requestId, CancellationToken ct = default)
    {
        var declined = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var d = (await db.Database.SqlQueryRaw<DeclinedRow>(DeclineSql, Uuid("id", requestId), Uuid("me", me)).ToListAsync(c)).FirstOrDefault();
            if (d is null) return BuddyResult<DeclinedRow?>.Success(null);
            await notices.DeleteAsync(NoticeKinds.JoinRequest, requestId, [me], c);
            await notices.UpsertAsync([new NoticeUpsert(d.RequesterId, NoticeKinds.JoinDeclined, d.TripId, me)], c);
            await tx.CommitAsync(c);
            return BuddyResult<DeclinedRow?>.Success(d);
        }, ct, logger));
        if (!declined.Ok) return Fail<bool>(declined.ErrorType!);
        var row = declined.Value;
        if (row is null)
            return (await db.Database.SqlQueryRaw<RequestRow>(ReadRequestSql, Uuid("id", requestId), Uuid("me", me)).ToListAsync(ct)).Count == 0
                ? Fail<bool>(SocialErrorTypes.TripNotFound)
                : Fail<bool>(SocialErrorTypes.JoinRequestGone);
        await hints.PlanChangedAsync(row.TripId, OutingLive.Requests, [me, row.RequesterId]);
        await hints.PlanChangedAsync(null, OutingLive.Limits, [row.RequesterId]);
        return BuddyResult<bool>.Success(true);
    }

    private static BuddyResult<T> Fail<T>(string type, object? data = null) => BuddyResult<T>.Fail(type, data);

    internal sealed class SendState
    {
        public Guid? OwnerUserId { get; set; }
        public string Kind { get; set; } = OutingKinds.Plan;
        public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public short Seats { get; set; }
        public short MemberCount { get; set; }
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public bool NotEnded { get; set; }
        public bool OwnerOk { get; set; }
        public bool MeOk { get; set; }
        public bool Blocked { get; set; }
        public bool BlockedWithMember { get; set; }
        public bool Friend { get; set; }
        public string? MyGender { get; set; }
        public bool GenderReview { get; set; }
        public string MyName { get; set; } = string.Empty;
        public string? MemberStatus { get; set; }
        public bool InviteLive { get; set; }
        public int Pending { get; set; }
        public bool Waiting { get; set; }
        public DateTime? DeclinedAt { get; set; }
    }

    private sealed class ReplayRow
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Note { get; set; }
    }

    private sealed class EndedRow
    {
        public Guid Id { get; set; }
        public Guid OwnerUserId { get; set; }
    }

    private sealed class ListRow : OutingPersonCols
    {
        public Guid RequestId { get; set; }
        public string? Note { get; set; }
        public bool ViaLink { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsFriend { get; set; }
    }

    private sealed class RequestRow
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public Guid RequesterId { get; set; }
        public string Status { get; set; } = string.Empty;
        public bool ViaLink { get; set; }
    }

    private sealed class AcceptCheck
    {
        public string Kind { get; set; } = OutingKinds.Plan;
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public short Seats { get; set; }
        public short MemberCount { get; set; }
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public bool NotEnded { get; set; }
        public string? HisGender { get; set; }
        public bool HisReview { get; set; }
        public bool Blocked { get; set; }
        public bool BlockedWithMember { get; set; }
        public bool HisOk { get; set; }
        public string MyName { get; set; } = string.Empty;
        public string? HisStatus { get; set; }
    }

    private sealed class DeclinedRow
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public Guid RequesterId { get; set; }
    }
}

// One member joins inside the caller's transaction, after the trip row lock: seat (IOutingSeats), member row, chat member +
// system line, the joiner's other open items on this outing closed, and when that was the last seat the others' waiting
// requests (OutingSeatsFull). Null = no seat (the caller rolls back: TripFull).
internal static class OutingMemberAdd
{
    internal sealed record Added(Guid MemberId, int Version, int MemberCount, Guid RoomId, IReadOnlyList<Guid> SeatsFullClosed);

    internal static readonly string UpsertMemberSql = $"""
        INSERT INTO "TripMembers" AS m ("Id", "TripId", "UserId", "Status", "InvitedByUserId", "InvitedAt", "InviteExpiresAt", "JoinedAt",
                                        "RespondedAt", "CreatedAt", "UpdatedAt", "Version", "JoinedVia")
        VALUES (gen_random_uuid(), @trip, @him, '{TripMemberStatuses.Joined}', @by, now(), now(), now(), now(), now(), now(), 1, @via)
        ON CONFLICT ("TripId", "UserId") DO UPDATE SET "Status" = '{TripMemberStatuses.Joined}', "JoinedVia" = EXCLUDED."JoinedVia",
            "InvitedByUserId" = EXCLUDED."InvitedByUserId", "JoinedAt" = now(), "RespondedAt" = now(), "EndedAt" = NULL,
            "ExpensePromptDoneAt" = NULL, "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."Status" NOT IN ('{TripMemberStatuses.Joined}', '{TripMemberStatuses.Removed}')
        RETURNING m."Id", m."Version"
        """;

    // A waiting request (link request, public request) of the joiner on this outing closes; its owner notice goes.
    internal static readonly string CloseOpenSql = $"""
        WITH c AS (
          UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          WHERE "TripId" = @trip AND "RequesterId" = @him AND "Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING "Id"),
        n AS (DELETE FROM "UserNotices" u USING c WHERE u."Kind" = '{NoticeKinds.JoinRequest}' AND u."TripId" = c."Id")
        DELETE FROM "UserNotices" i WHERE i."UserId" = @him AND i."TripId" = @trip AND i."Kind" = '{NoticeKinds.PlanInvite}'
        """;

    public static async Task<Added?> AddAsync(ApplicationDbContext db, IOutingSeats seats, ITripGroupChat chat, INoticeWriter notices,
        Guid tripId, Guid him, Guid by, string via, CancellationToken ct)
    {
        var count = await seats.TakeAsync(tripId, ct);
        if (count is null) return null;
        var row = (await db.Database.SqlQueryRaw<MemberRow>(UpsertMemberSql, Uuid("trip", tripId), Uuid("him", him), Uuid("by", by),
            Text("via", via)).ToListAsync(ct)).FirstOrDefault();
        // The row was Joined or Removed after all: the caller's checks missed it, so nothing must commit.
        if (row is null) throw new InvalidOperationException("Member row is Joined or Removed under the trip lock.");
        await db.Database.ExecuteSqlRawAsync(CloseOpenSql, [Uuid("trip", tripId), Uuid("him", him)], ct);
        var room = await chat.OnMemberJoinedAsync(tripId, him, ct);
        var full = await OutingSeatsFull.CloseWaitingAsync(db, notices, tripId, him, ct);
        return new Added(row.Id, row.Version, count.Value, room, full);
    }

    private sealed class MemberRow
    {
        public Guid Id { get; set; }
        public int Version { get; set; }
    }
}

// lock_timeout 1 s on user-facing writes: a lock wait past it answers 429 TooManyRequests (Retry-After 2), never 500.
internal static class LockTimeout
{
    private const string LockNotAvailable = "55P03";

    public static Task SetAsync(ApplicationDbContext db, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '1s'", ct);

    public static async Task<BuddyResult<T>> RunAsync<T>(Func<Task<BuddyResult<T>>> unit)
    {
        try
        {
            return await unit();
        }
        catch (Exception ex) when (IsLockTimeout(ex))
        {
            return BuddyResult<T>.Fail(SocialErrorTypes.TooManyRequests);
        }
    }

    // The same 1 s rule for a unit that does not answer a BuddyResult: a lock wait gives whenTimedOut (the caller's 429).
    public static async Task<T> RunAsync<T>(Func<Task<T>> unit, T whenTimedOut)
    {
        try
        {
            return await unit();
        }
        catch (Exception ex) when (IsLockTimeout(ex))
        {
            return whenTimedOut;
        }
    }

    public static bool IsLockTimeout(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is PostgresException { SqlState: LockNotAvailable }) return true;
        return false;
    }
}

// The person columns of PersonLiteDto from a Users alias and a LEFT JOINed UserProfiles alias (fixed "P*" column names; a
// missing user reads an empty id).
internal static class OutingPeople
{
    public static string Columns(string user, string profile) => $"""
        COALESCE({user}."Id", '00000000-0000-0000-0000-000000000000'::uuid) AS "PUserId", COALESCE({user}."Name", '') AS "PName", {user}."ProfilePhotoUrl" AS "PPhoto",
        COALESCE({user}."CompletedTripsCount", 0) AS "PTrips", {profile}."BirthYear" AS "PBirthYear", {profile}."BirthMonth" AS "PBirthMonth",
        {profile}."HomeCityName" AS "PHomeCity", {profile}."LastActiveDate" AS "PLastActive",
        {ActiveLines.PlusBadgeSql($"{user}.\"Id\"", profile)} AS "PPlus"
        """;

    // A block either way between a person (column or parameter) and any Joined member of the outing (alias of Trips).
    public static string BlockedWithMembers(string tripAlias, string user) => $"""
        EXISTS (SELECT 1 FROM "TripMembers" bm JOIN "UserBlocks" mb
                  ON (mb."BlockerId" = {user} AND mb."BlockedId" = bm."UserId") OR (mb."BlockerId" = bm."UserId" AND mb."BlockedId" = {user})
                WHERE bm."TripId" = {tripAlias}."Id" AND bm."Status" = '{TripMemberStatuses.Joined}' AND bm."UserId" <> {user})
        """;

    public static PersonLiteDto Lite(OutingPersonCols r, DateOnly todayIst, bool paymentOn, string? username = null) => new()
    {
        UserId = r.PUserId,
        Name = r.PName,
        PhotoUrl = CloudinaryThumb.Apply(r.PPhoto, CloudinaryThumb.PersonFace),
        Initial = SocialRules.Initial(r.PName),
        Age = r.PBirthYear is > 0 && r.PBirthMonth is > 0 ? OutingClock.Age(r.PBirthYear.Value, r.PBirthMonth.Value, todayIst) : null,
        HomeCity = r.PHomeCity,
        Level = TravelLevels.Level(r.PTrips),
        Plus = ActiveLines.Badge(paymentOn, r.PPlus),
        ActiveLine = ActiveLines.Of(r.PLastActive, todayIst),
        Username = username,
    };
}

internal class OutingPersonCols
{
    public Guid PUserId { get; set; }
    public string PName { get; set; } = string.Empty;
    public string? PPhoto { get; set; }
    public int PTrips { get; set; }
    public short? PBirthYear { get; set; }
    public short? PBirthMonth { get; set; }
    public string? PHomeCity { get; set; }
    public DateOnly? PLastActive { get; set; }
    public bool PPlus { get; set; }
}

// Hourly safety net: Waiting requests of an outing that no longer takes writes (locked, hidden, completed, ended, deleted)
// end Closed and their owner notices go. Batches of 2,000, rows locked by another transaction are skipped.
public sealed class OutingJoinExpiryJob(ApplicationDbContext db) : IBuddyFeatureJob
{
    public string Name => "outing-join-expiry";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public TimeOnly? DailyAtIst => null;

    private const int Batch = 2000;

    internal static readonly string CloseSql = $"""
        WITH k AS (
          SELECT j."Id" FROM "TripJoinRequests" j
          WHERE j."Status" = '{JoinRequestStatuses.Waiting}'
            AND NOT EXISTS (SELECT 1 FROM "Trips" t WHERE t."Id" = j."TripId" AND {OutingSql.Writable("t")} AND t."EndsAt" > now())
          LIMIT {Batch} FOR NO KEY UPDATE SKIP LOCKED),
        r AS (
          UPDATE "TripJoinRequests" j SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          FROM k WHERE j."Id" = k."Id"
          RETURNING j."Id"),
        n AS (DELETE FROM "UserNotices" WHERE "Kind" = '{NoticeKinds.JoinRequest}' AND "TripId" IN (SELECT "Id" FROM r))
        SELECT count(*)::int AS "Value" FROM r
        """;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var total = 0;
        for (var i = 0; i < 10; i++) // batch-loop: bounded, each batch one statement
        {
            var n = (await db.Database.SqlQueryRaw<int>(CloseSql).ToListAsync(ct)).First();
            total += n;
            if (n < Batch) break;
        }
        return total;
    }
}
