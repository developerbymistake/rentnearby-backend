using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Buddy.Be2;

// Private invites (06 section 5): the owner invites his FRIENDS only; being invited never uses a plan slot. An invite lives
// 7 days (or until the outing ends), at most 30 sent per owner per rolling 24 h (durable, from TripMembers.InvitedAt), and an
// outing never holds more joined + waiting invites than Seats. Accept re-checks seat, gender, ban, block and the write state.
// Lock order: owner sender lock -> pair locks (owner, invitee) -> trip row -> TripMembers -> IOutingSeats -> UserNotices -> OutboxMessages.
public sealed class TripInviteService(
    ApplicationDbContext db, INoticeWriter notices, IBuddyLiveHints hints, TimeProvider clock, ILogger<TripInviteService> logger,
    ITripGroupChat groupChat, IOutingSeats seats, SocialAfterCommit afterCommit, IPaymentFeatureReader payment, OutingReader cards)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ------------------------------------------------------------------ candidates (friends of the owner)

    // Keyset over the owner's friendships, newest first (ix_friendships_user_created); q = name prefix. state per friend.
    private static readonly string CandidatesSql = $"""
        SELECT fs."CreatedAt" AS "Since", m."Status" AS "MemberStatus", COALESCE(m."InviteExpiresAt" > now(), FALSE) AS "InviteLive",
               EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = fs."FriendUserId"
                       AND r."Status" = '{JoinRequestStatuses.Waiting}') AS "Requested",
               p."Gender", (p."GenderReviewAt" IS NOT NULL) AS "GenderReview", t."JoinGender", u."Username",
               {OutingPeople.BlockedWithMembers("t", "fs.\"FriendUserId\"")} AS "BlockedWithMember",
               {OutingPeople.Columns("u", "p")}
        FROM "Trips" t
        JOIN {FriendSql.Friendships} fs ON fs."UserId" = t."OwnerUserId"
        JOIN "Users" u ON u."Id" = fs."FriendUserId" AND {ActiveSeeker("u")}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = fs."FriendUserId"
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
          AND NOT {BlockedEitherWay("@me", "fs.\"FriendUserId\"")}
          AND (@q = '' OR lower(u."Name") LIKE @q)
          AND (@first OR (fs."CreatedAt", fs."FriendUserId") < (@at, @id))
        ORDER BY fs."CreatedAt" DESC, fs."FriendUserId" DESC
        LIMIT @take
        """;

    private static readonly string OwnsSql = $"""
        SELECT 1 AS "Value" FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
        """;

    public async Task<BuddyResult<PageDto<InviteCandidateDto>>> CandidatesAsync(
        Guid me, Guid tripId, string? q, (DateTime At, Guid Id, int Depth)? cursor, int limit, CancellationToken ct = default)
    {
        var prefix = (q ?? string.Empty).Trim().ToLowerInvariant();
        var rows = await db.Database.SqlQueryRaw<CandidateRow>(CandidatesSql, Uuid("me", me), Uuid("trip", tripId),
            Text("q", prefix.Length == 0 ? string.Empty : LikePrefix(prefix)), Bool("first", cursor is null),
            At("at", cursor?.At ?? DateTime.UtcNow), Uuid("id", cursor?.Id ?? Guid.Empty), Int("take", limit + 1)).ToListAsync(ct);
        if (rows.Count == 0 && (await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return BuddyResult<PageDto<InviteCandidateDto>>.Fail(SocialErrorTypes.TripNotFound);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst(Now);
        var page = rows.Take(limit).ToList();
        var last = page.LastOrDefault();
        return BuddyResult<PageDto<InviteCandidateDto>>.Success(new PageDto<InviteCandidateDto>
        {
            Items = page.Select(r =>
            {
                var (state, reason) = CandidateState(r.MemberStatus, r.InviteLive, r.Requested, r.BlockedWithMember,
                    OutingGenderRule.CanJoin(r.JoinGender, r.Gender, r.GenderReview));
                return new InviteCandidateDto { Person = OutingPeople.Lite(r, today, paymentOn, r.Username), State = state, Reason = reason };
            }).ToList(),
            NextCursor = rows.Count > limit && last is not null ? KeysetCursor.Sign(last.Since, last.PUserId, (cursor?.Depth ?? 1) + 1) : null,
        });
    }

    internal const string ReasonGender = "gender";
    internal const string ReasonBanned = "banned";
    internal const string ReasonBlocked = "blocked";

    // Pure: member > invited > requested > cannot (banned, block with a member, gender) > none.
    internal static (string State, string? Reason) CandidateState(string? memberStatus, bool inviteLive, bool requested, bool blockedWithMember, bool canJoin)
    {
        if (memberStatus == TripMemberStatuses.Joined) return (InviteCandidateStates.Member, null);
        if (memberStatus == TripMemberStatuses.Invited && inviteLive) return (InviteCandidateStates.Invited, null);
        if (requested) return (InviteCandidateStates.Requested, null);
        if (memberStatus == TripMemberStatuses.Removed) return (InviteCandidateStates.Cannot, ReasonBanned);
        if (blockedWithMember) return (InviteCandidateStates.Cannot, ReasonBlocked);
        if (!canJoin) return (InviteCandidateStates.Cannot, ReasonGender);
        return (InviteCandidateStates.None, null);
    }

    // ------------------------------------------------------------------ invite (owner)

    private static readonly string LockTripSql = $"""
        SELECT t."Kind", t."State", t."LockedAt", t."HiddenByAdminAt", (t."EndsAt" > now()) AS "NotEnded", t."EndsAt", t."Seats",
               t."MemberCount", t."JoinGender", COALESCE(o."Name", '') AS "OwnerName",
               (SELECT count(*)::int FROM "TripMembers" w WHERE w."TripId" = t."Id" AND w."Status" = '{TripMemberStatuses.Invited}'
                  AND w."InviteExpiresAt" > now()) AS "LiveInvites",
               (SELECT count(*)::int FROM "TripMembers" s WHERE s."InvitedByUserId" = @owner AND s."InvitedAt" > now() - interval '24 hours'
                  AND s."JoinedVia" = '{TripJoinedVia.Invite}') AS "SentToday"
        FROM "Trips" t JOIN "Users" o ON o."Id" = t."OwnerUserId"
        WHERE t."Id" = @trip AND t."OwnerUserId" = @owner AND {OutingSql.Visible("t")}
        FOR NO KEY UPDATE OF t
        """;

    // Seconds until enough of the owner's invites of the last 24 h have aged out for this batch.
    private static readonly string InviteSlotWaitSql = $"""
        SELECT CEIL(EXTRACT(EPOCH FROM (s."InvitedAt" + interval '24 hours' - now())))::int AS "Value"
        FROM "TripMembers" s WHERE s."InvitedByUserId" = @owner AND s."InvitedAt" > now() - interval '24 hours'
          AND s."JoinedVia" = '{TripJoinedVia.Invite}'
        ORDER BY s."InvitedAt" OFFSET @skip LIMIT 1
        """;

    // One row per asked id: may this person be invited now.
    private static readonly string TargetsSql = $"""
        SELECT x.id AS "UserId",
               COALESCE({ActiveSeeker("u")}, FALSE) AS "IsActive",
               {FriendSql.AreFriends("@owner", "x.\"id\"")} AS "IsFriend",
               {BlockedEitherWay("@owner", "x.\"id\"")} AS "Blocked",
               {OutingPeople.BlockedWithMembers("t", "x.\"id\"")} AS "BlockedWithMember",
               p."Gender", (p."GenderReviewAt" IS NOT NULL) AS "GenderReview",
               m."Status" AS "MemberStatus", COALESCE(m."InviteExpiresAt" > now(), FALSE) AS "InviteLive"
        FROM unnest(@ids) AS x(id)
        JOIN "Trips" t ON t."Id" = @trip
        LEFT JOIN "Users" u ON u."Id" = x.id
        LEFT JOIN "UserProfiles" p ON p."UserId" = x.id
        LEFT JOIN "TripMembers" m ON m."TripId" = @trip AND m."UserId" = x.id
        """;

    // A Joined, Removed (banned) or live Invited row is never touched (the guard repeats the outcome under the lock).
    // A person invited again within 24 h keeps the first InvitedAt and gets no second push (cancel + re-invite cannot re-ring).
    private static readonly string UpsertSql = $"""
        INSERT INTO "TripMembers" AS m ("Id", "TripId", "UserId", "Status", "InvitedByUserId", "InvitedAt", "InviteExpiresAt", "CreatedAt",
                                        "UpdatedAt", "Version", "JoinedVia")
        SELECT gen_random_uuid(), @trip, x.id, '{TripMemberStatuses.Invited}', @owner, now(), @expires, now(), now(), 1, '{TripJoinedVia.Invite}'
        FROM unnest(@ids) AS x(id)
        ON CONFLICT ("TripId", "UserId") DO UPDATE SET
            "Status" = '{TripMemberStatuses.Invited}', "InvitedByUserId" = EXCLUDED."InvitedByUserId",
            "InvitedAt" = CASE WHEN m."InvitedAt" > now() - interval '24 hours' THEN m."InvitedAt" ELSE now() END,
            "InviteExpiresAt" = EXCLUDED."InviteExpiresAt", "RespondedAt" = NULL, "EndedAt" = NULL, "JoinedVia" = '{TripJoinedVia.Invite}',
            "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."Status" NOT IN ('{TripMemberStatuses.Joined}', '{TripMemberStatuses.Removed}')
          AND NOT (m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now())
        RETURNING m."Id", m."UserId", m."Version", (m."InvitedAt" = now()) AS "Fresh"
        """;

    public async Task<BuddyResult<TripInviteResultDto>> InviteAsync(Guid tripId, Guid ownerId, IReadOnlyList<Guid> userIds, CancellationToken ct = default)
    {
        var ids = userIds.Where(id => id != ownerId).Distinct().ToArray();
        if (ids.Length == 0 || ids.Length > BuddyLimits.InviteIdsMax) return Fail<TripInviteResultDto>(SocialErrorTypes.InvalidPlan, new { field = "userIds" });
        IReadOnlyCollection<Guid> invitedNow = [];
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            // The daily invite cap spans every outing of the owner: SentToday is read only under his sender lock.
            await BuddyLocks.LockSenderAsync(db, ownerId, c);
            await BuddyLocks.LockPairsAsync(db, ownerId, ids, c);
            var trip = (await db.Database.SqlQueryRaw<TripRow>(LockTripSql, Uuid("trip", tripId), Uuid("owner", ownerId)).ToListAsync(c)).FirstOrDefault();
            if (trip is null) return Fail<TripInviteResultDto>(SocialErrorTypes.TripNotFound);
            if (trip.State == OutingStates.Active && !trip.NotEnded) return Fail<TripInviteResultDto>(SocialErrorTypes.TripCompleted);
            if (OutingWriteGate.Refusal(trip.State, trip.LockedAt, trip.HiddenByAdminAt, isOwner: true) is { } refusal)
                return Fail<TripInviteResultDto>(refusal);

            var targets = await db.Database.SqlQueryRaw<TargetRow>(TargetsSql, Uuid("owner", ownerId), Uuid("trip", tripId), Uuids("ids", ids)).ToListAsync(c);
            var outcomes = targets.ToDictionary(r => r.UserId, r => Outcome(r, trip.JoinGender));
            var toInvite = ids.Where(id => outcomes.GetValueOrDefault(id, InviteOutcomes.NotBuddy) == InviteOutcomes.Invited).ToArray();
            var seatsLeft = Math.Max(0, trip.Seats - trip.MemberCount - trip.LiveInvites);
            if (toInvite.Length > seatsLeft) return Fail<TripInviteResultDto>(SocialErrorTypes.TripFull);
            if (trip.SentToday + toInvite.Length > OutingLimits.InvitesPerDay)
            {
                var skip = trip.SentToday + toInvite.Length - OutingLimits.InvitesPerDay - 1;
                var left = await db.Database.SqlQueryRaw<int>(InviteSlotWaitSql, Uuid("owner", ownerId), Int("skip", skip)).ToListAsync(c);
                return Fail<TripInviteResultDto>(SocialErrorTypes.TooManyRequests,
                    left.Count == 0 ? null : new { scope = "daily", retryAfterSeconds = Math.Max(1, left[0]) });
            }

            var written = new Dictionary<Guid, (Guid MemberId, int Version)>();
            if (toInvite.Length > 0)
            {
                var expires = InviteExpiresAt(Now, Utc(trip.EndsAt));
                var upserted = await db.Database.SqlQueryRaw<UpsertRow>(UpsertSql,
                    Uuid("trip", tripId), Uuid("owner", ownerId), At("expires", expires), Uuids("ids", toInvite)).ToListAsync(c);
                foreach (var u in upserted) written[u.UserId] = (u.Id, u.Version);
                var fresh = upserted.Where(u => u.Fresh).Select(u => u.UserId).ToHashSet();
                await notices.UpsertAsync(written.Select(w => new NoticeUpsert(w.Key, NoticeKinds.PlanInvite, tripId, ownerId, w.Value.MemberId)).ToList(), c);
                await notices.DeleteAsync(NoticeKinds.MemberRemoved, tripId, written.Keys.ToList(), c);
                await notices.PushAsync(written.Where(w => fresh.Contains(w.Key)).Select(w =>
                    OutingPushCopy.Invite(w.Key, w.Value.MemberId, w.Value.Version, tripId, trip.Kind, trip.OwnerName)).ToList(), c);
            }
            await tx.CommitAsync(c);
            invitedNow = written.Keys.ToList();
            return BuddyResult<TripInviteResultDto>.Success(new TripInviteResultDto
            {
                Results = ids.Select(id =>
                {
                    var outcome = outcomes.GetValueOrDefault(id, InviteOutcomes.NotBuddy);
                    if (outcome == InviteOutcomes.Invited && !written.ContainsKey(id)) outcome = InviteOutcomes.AlreadyInvited;
                    return new TripInviteOutcomeDto { UserId = id, Outcome = outcome, MemberId = written.TryGetValue(id, out var w) ? w.MemberId : null };
                }).ToList(),
                SeatsLeft = Math.Max(0, seatsLeft - written.Count),
            });
        }, ct, logger));
        if (invitedNow.Count > 0)
        {
            notices.Wake();
            await hints.PlanChangedAsync(tripId, OutingLive.Requests, invitedNow);
            await hints.PlanChangedAsync(tripId, OutingLive.Members, [ownerId]);
        }
        return result;
    }

    // An invite lives 7 days, never past the end of the outing.
    public static DateTime InviteExpiresAt(DateTime nowUtc, DateTime endsAtUtc)
    {
        var week = nowUtc + OutingLimits.InviteLinkLife;
        return endsAtUtc < week ? endsAtUtc : week;
    }

    // Pure: the outcome of one asked person (NotBuddy now reads "not a friend").
    internal static string Outcome(TargetRow r, string joinGender)
    {
        if (!r.IsActive || !r.IsFriend || r.Blocked || r.BlockedWithMember) return InviteOutcomes.NotBuddy;
        if (r.MemberStatus == TripMemberStatuses.Joined) return InviteOutcomes.AlreadyOnTrip;
        if (r.MemberStatus == TripMemberStatuses.Invited && r.InviteLive) return InviteOutcomes.AlreadyInvited;
        if (r.MemberStatus == TripMemberStatuses.Removed) return InviteOutcomes.NotBuddy;
        if (!OutingGenderRule.CanJoin(joinGender, r.Gender, r.GenderReview)) return InviteOutcomes.NotBuddy;
        return InviteOutcomes.Invited;
    }

    private static readonly string CancelSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Cancelled}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = "Version" + 1
        WHERE "TripId" = @trip AND "UserId" = @user AND "Status" IN ('{TripMemberStatuses.Invited}', '{TripMemberStatuses.Declined}')
          AND EXISTS (SELECT 1 FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @owner)
        """;

    // Idempotent; 404 only when the outing is not the caller's.
    public async Task<BuddyResult<TripStatusDto>> CancelAsync(Guid tripId, Guid ownerId, Guid userId, CancellationToken ct = default)
    {
        if ((await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", ownerId), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return Fail<TripStatusDto>(SocialErrorTypes.TripNotFound);
        var changed = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var n = await db.Database.ExecuteSqlRawAsync(CancelSql, [Uuid("trip", tripId), Uuid("user", userId), Uuid("owner", ownerId)], c);
            if (n > 0) await notices.DeleteAsync(NoticeKinds.PlanInvite, tripId, [userId], c);
            await tx.CommitAsync(c);
            return BuddyResult<int>.Success(n);
        }, ct, logger));
        if (!changed.Ok) return Fail<TripStatusDto>(changed.ErrorType!);
        if (changed.Value > 0) await hints.PlanChangedAsync(tripId, OutingLive.Requests, [userId]);
        return BuddyResult<TripStatusDto>.Success(new TripStatusDto { Status = TripMemberStatuses.Cancelled });
    }

    // ------------------------------------------------------------------ the invitee: read, accept, decline

    private static readonly string InviteSql = $"""
        SELECT m."Id" AS "MemberId", m."Status" AS "MemberStatus", m."InvitedAt", m."InviteExpiresAt", m."Version" AS "MemberVersion",
               t."OwnerUserId", (t."EndsAt" > now()) AS "NotEnded",
               mp."Gender" AS "MyGender", (mp."GenderReviewAt" IS NOT NULL) AS "GenderReview", COALESCE(me."Name", '') AS "MyName",
               (NOT {OutingSql.NotBlocked("t", "@me")} OR NOT {OutingSql.NoBlockWithMembers("t", "@me")}) AS "Blocked",
               t."Id" AS "TripId", t."Kind", t."JoinGender", t."State", t."LockedAt", t."HiddenByAdminAt"
        FROM "TripMembers" m
        JOIN "Trips" t ON t."Id" = m."TripId" AND {OutingSql.Visible("t")}
        JOIN "Users" o ON o."Id" = t."OwnerUserId" AND {ActiveSeeker("o")}
        JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "UserProfiles" mp ON mp."UserId" = @me
        WHERE m."Id" = @member AND m."UserId" = @me
        """;

    // GET /trips/invites/{memberId}: the caller's own live invite only; anything else is the one 404.
    public async Task<BuddyResult<InviteDto>> GetAsync(Guid memberId, Guid me, CancellationToken ct = default)
    {
        var row = await ReadAsync(memberId, me, ct);
        if (row is null || row.Blocked || row.HiddenByAdminAt is not null || row.MemberStatus != TripMemberStatuses.Invited
            || Utc(row.InviteExpiresAt) <= Now)
            return Fail<InviteDto>(SocialErrorTypes.TripNotFound);
        if ((await cards.CardsAsync(me, [row.TripId], ct)).GetValueOrDefault(row.TripId) is not { } card) return Fail<InviteDto>(SocialErrorTypes.TripNotFound);
        card.MyState = OutingMyStates.Invited;
        return BuddyResult<InviteDto>.Success(new InviteDto
        {
            MemberId = row.MemberId, Outing = card, InvitedBy = card.Owner, CreatedAt = Utc(row.InvitedAt),
        });
    }

    private static readonly string AcceptSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Joined}', "JoinedAt" = now(), "RespondedAt" = now(), "EndedAt" = NULL,
               "ExpensePromptDoneAt" = NULL, "JoinedVia" = '{TripJoinedVia.Invite}', "UpdatedAt" = now(), "Version" = "Version" + 1
        WHERE "Id" = @member AND "UserId" = @me AND "Status" = '{TripMemberStatuses.Invited}' AND "InviteExpiresAt" > now()
        RETURNING "Version" AS "Value"
        """;

    // State-idempotent: an accepted invite answers joined again.
    public async Task<BuddyResult<JoinResultDto>> AcceptAsync(Guid memberId, Guid me, CancellationToken ct = default)
    {
        var first = await ReadAsync(memberId, me, ct);
        if (first is null || first.Blocked) return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
        if (first.MemberStatus == TripMemberStatuses.Joined) return Joined(first.TripId);
        var owner = first.OwnerUserId;
        var tripId = first.TripId;

        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockPairAsync(db, owner, me, c);
            await BuddyLocks.LockTripAsync(db, tripId, c);
            var row = await ReadAsync(memberId, me, c);
            if (row is null || row.Blocked || row.HiddenByAdminAt is not null) return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
            if (row.MemberStatus == TripMemberStatuses.Joined) return Joined(tripId);
            if (row.MemberStatus != TripMemberStatuses.Invited || Utc(row.InviteExpiresAt) <= Now) return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
            if (row.State != OutingStates.Active || !row.NotEnded) return Fail<JoinResultDto>(SocialErrorTypes.TripCompleted);
            if (row.LockedAt is not null) return Fail<JoinResultDto>(SocialErrorTypes.OutingReadOnly);
            if (!OutingGenderRule.CanJoin(row.JoinGender, row.MyGender, row.GenderReview))
                return Fail<JoinResultDto>(SocialErrorTypes.TripGenderMismatch, new { joinGender = row.JoinGender });
            if (await seats.TakeAsync(tripId, c) is null) return Fail<JoinResultDto>(SocialErrorTypes.TripFull);
            var version = (await db.Database.SqlQueryRaw<int>(AcceptSql, Uuid("member", memberId), Uuid("me", me)).ToListAsync(c)).FirstOrDefault();
            if (version == 0) return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
            await db.Database.ExecuteSqlRawAsync(OutingMemberAdd.CloseOpenSql, [Uuid("trip", tripId), Uuid("him", me)], c);
            var full = await OutingSeatsFull.CloseWaitingAsync(db, notices, tripId, me, c);
            await groupChat.OnMemberJoinedAsync(tripId, me, c);
            await notices.UpsertAsync([new NoticeUpsert(owner, NoticeKinds.PlanJoined, tripId, me)], c);
            await notices.PushAsync([OutingPushCopy.MemberJoined(owner, tripId, me, row.Kind, row.MyName)], c);
            await tx.CommitAsync(c);
            afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Members, owner, me);
            afterCommit.Plan(tripId, OutingLive.Requests, me);
            OutingSeatsFull.Hint(afterCommit, tripId, owner, full);
            afterCommit.Watchers(tripId, OutingLive.Page);
            return Joined(tripId);
        }, ct, logger));
        if (result.Ok) await afterCommit.FlushAsync(ct);
        return result;
    }

    private static readonly string DeclineSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Declined}', "RespondedAt" = now(), "EndedAt" = now(), "UpdatedAt" = now(),
               "Version" = "Version" + 1
        WHERE "Id" = @member AND "UserId" = @me AND "Status" = '{TripMemberStatuses.Invited}' AND "InviteExpiresAt" > now()
        RETURNING "TripId" AS "Value"
        """;

    // Silent and idempotent: the owner keeps seeing the invite as waiting until it expires.
    public async Task<BuddyResult<TripStatusDto>> DeclineAsync(Guid memberId, Guid me, CancellationToken ct = default)
    {
        var trip = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var t = (await db.Database.SqlQueryRaw<Guid>(DeclineSql, Uuid("member", memberId), Uuid("me", me)).ToListAsync(c)).FirstOrDefault();
            if (t != Guid.Empty) await notices.DeleteAsync(NoticeKinds.PlanInvite, t, [me], c);
            await tx.CommitAsync(c);
            return BuddyResult<Guid>.Success(t);
        }, ct, logger));
        if (!trip.Ok) return Fail<TripStatusDto>(trip.ErrorType!);
        if (trip.Value != Guid.Empty) await hints.PlanChangedAsync(trip.Value, OutingLive.Requests, [me]);
        return BuddyResult<TripStatusDto>.Success(new TripStatusDto { Status = TripMemberStatuses.Declined });
    }

    private static BuddyResult<JoinResultDto> Joined(Guid tripId)
        => BuddyResult<JoinResultDto>.Success(new JoinResultDto { State = OutingJoinStates.Joined, TripId = tripId });

    private async Task<InviteRow?> ReadAsync(Guid memberId, Guid me, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<InviteRow>(InviteSql, Uuid("member", memberId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();

    private static BuddyResult<T> Fail<T>(string type, object? data = null) => BuddyResult<T>.Fail(type, data);

    private sealed class CandidateRow : OutingPersonCols
    {
        public DateTime Since { get; set; }
        public string? MemberStatus { get; set; }
        public bool InviteLive { get; set; }
        public bool Requested { get; set; }
        public string? Gender { get; set; }
        public bool GenderReview { get; set; }
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public string? Username { get; set; }
        public bool BlockedWithMember { get; set; }
    }

    private sealed class TripRow
    {
        public string Kind { get; set; } = OutingKinds.Plan;
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public bool NotEnded { get; set; }
        public DateTime EndsAt { get; set; }
        public short Seats { get; set; }
        public short MemberCount { get; set; }
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public string OwnerName { get; set; } = string.Empty;
        public int LiveInvites { get; set; }
        public int SentToday { get; set; }
    }

    internal sealed class TargetRow
    {
        public Guid UserId { get; set; }
        public bool IsActive { get; set; }
        public bool IsFriend { get; set; }
        public bool Blocked { get; set; }
        public bool BlockedWithMember { get; set; }
        public string? Gender { get; set; }
        public bool GenderReview { get; set; }
        public string? MemberStatus { get; set; }
        public bool InviteLive { get; set; }
    }

    private sealed class UpsertRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public int Version { get; set; }
        public bool Fresh { get; set; }
    }

    private sealed class InviteRow
    {
        public Guid TripId { get; set; }
        public string Kind { get; set; } = OutingKinds.Plan;
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public Guid MemberId { get; set; }
        public string MemberStatus { get; set; } = string.Empty;
        public DateTime InvitedAt { get; set; }
        public DateTime InviteExpiresAt { get; set; }
        public int MemberVersion { get; set; }
        public Guid OwnerUserId { get; set; }
        public bool NotEnded { get; set; }
        public string? MyGender { get; set; }
        public bool GenderReview { get; set; }
        public string MyName { get; set; } = string.Empty;
        public bool Blocked { get; set; }
    }
}
