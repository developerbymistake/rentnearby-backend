using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings.Invite;

// The invite link of a friends or private outing (ARCH 5.11). The code (122 random bits) travels only in the URL fragment and in
// POST bodies, is never logged, ends after 7 days or Seats uses, and rotates on demand and when a link-joined member is removed.
// Wrong, rotated, expired, used-up and ended codes, a block and a ban all answer the same 404. A gender-limited outing never
// joins from a link: the redeem becomes a Waiting request the owner sees (ViaLink).
public sealed class OutingInviteLinkService(
    ApplicationDbContext db, INoticeWriter notices, ITripGroupChat groupChat, IOutingSeats seats, SocialAfterCommit afterCommit,
    IRateLimitService limiter, OutingReader cards, ISeekerLimits seekerLimits, TimeProvider clock, ILogger<OutingInviteLinkService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public const string LinkPath = "/go/p#";
    public const string DefaultPublicBaseUrl = "https://developerbymistake.tech";

    // Copied from the old trip invite builder (TripInvites.PublicBaseUrl): config AppLinks:PublicBaseUrl, else the public host.
    public static string Url(string? configuredBaseUrl, Guid code)
    {
        var baseUrl = Uri.TryCreate(configuredBaseUrl?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? configuredBaseUrl!.Trim().TrimEnd('/')
            : DefaultPublicBaseUrl;
        return $"{baseUrl}{LinkPath}{code:N}";
    }

    public static bool TryCode(string? code, out Guid value) => Guid.TryParseExact(code?.Trim(), "N", out value);

    // ------------------------------------------------------------------ owner: read and rotate

    private static readonly string LinkSql = $"""
        SELECT t."InviteCode", t."InviteCodeExpiresAt", t."InviteLinkUses", t."Seats", t."Visibility"
        FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
        """;

    private static readonly string FreshCodeSet = $"""
        SET "InviteCode" = gen_random_uuid(), "InviteCodeExpiresAt" = now() + {Interval(OutingLimits.InviteLinkLife)}, "InviteLinkUses" = 0, "UpdatedAt" = now()
        """;

    private static readonly string RotateSql = $"""
        UPDATE "Trips" t {FreshCodeSet}
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND t."Visibility" <> '{OutingVisibilities.Public}' AND {OutingSql.Writable("t")}
        RETURNING t."InviteCode", t."InviteCodeExpiresAt", t."InviteLinkUses", t."Seats", t."Visibility"
        """;

    public async Task<BuddyResult<InviteLinkDto>> GetAsync(Guid me, Guid tripId, string? baseUrl, CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQueryRaw<LinkRow>(LinkSql, Uuid("trip", tripId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        if (row is null) return Fail<InviteLinkDto>(SocialErrorTypes.TripNotFound);
        if (row.Visibility == OutingVisibilities.Public) return Fail<InviteLinkDto>(SocialErrorTypes.UseJoinRequest, new { tripId });
        return BuddyResult<InviteLinkDto>.Success(ToDto(row, baseUrl));
    }

    public async Task<BuddyResult<InviteLinkDto>> RotateAsync(Guid me, Guid tripId, string? baseUrl, CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQueryRaw<LinkRow>(RotateSql, Uuid("trip", tripId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        if (row is not null) return BuddyResult<InviteLinkDto>.Success(ToDto(row, baseUrl));
        var read = (await db.Database.SqlQueryRaw<LinkRow>(LinkSql, Uuid("trip", tripId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        if (read is null) return Fail<InviteLinkDto>(SocialErrorTypes.TripNotFound);
        if (read.Visibility == OutingVisibilities.Public) return Fail<InviteLinkDto>(SocialErrorTypes.UseJoinRequest, new { tripId });
        var trip = await db.Trips.AsNoTracking().Where(t => t.Id == tripId).Select(t => new { t.State, t.HiddenByAdminAt }).FirstOrDefaultAsync(ct);
        return Fail<InviteLinkDto>(SocialErrorTypes.TripCompleted, new { state = RotateRefusalState(trip?.State, trip?.HiddenByAdminAt) });
    }

    // Why an active-only write did not happen. A hidden item reads as readOnly, so nothing about the hide is told.
    internal static string RotateRefusalState(string? state, DateTime? hiddenByAdminAt)
        => state != OutingStates.Active ? "ended" : hiddenByAdminAt is not null ? "readOnly" : "locked";

    // A link-joined member was removed (owner Remove or owner block): the code rotates inside the caller's transaction, which
    // already holds the trip row, so he cannot simply come back.
    private static readonly string RotateAfterRemoveSql = $"""
        UPDATE "Trips" t {FreshCodeSet}
        WHERE t."Id" = @trip
        """;

    internal static Task RotateAfterRemoveAsync(ApplicationDbContext db, Guid tripId, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync(RotateAfterRemoveSql, [Uuid("trip", tripId)], ct);

    private static InviteLinkDto ToDto(LinkRow r, string? baseUrl) => new()
    {
        Url = Url(baseUrl, r.InviteCode),
        ExpiresAt = Utc(r.InviteCodeExpiresAt),
        UsesLeft = Math.Max(0, r.Seats - r.InviteLinkUses),
    };

    // ------------------------------------------------------------------ preview and redeem (any seeker with the code)

    // The outing behind a code, as the caller sees it. Only a live code of a friends / private outing that is not hidden, not
    // deleted and has no block with the caller (owner or any member) is found.
    private static readonly string CodeStateSql = $"""
        SELECT t."Id" AS "TripId", t."Kind", t."JoinGender", t."Seats", t."MemberCount", t."State", t."LockedAt",
               t."OwnerUserId", t."Visibility", t."InviteLinkUses", t."About",
               (t."InviteCodeExpiresAt" > now() AND t."InviteLinkUses" < t."Seats") AS "CodeLive",
               (t."EndsAt" > now()) AS "NotEnded",
               COALESCE(me."IsActive" AND me."RoleId" = {TravellerOnly.SeekerRoleSql}, FALSE) AS "MeOk",
               mp."Gender" AS "MyGender", (mp."GenderReviewAt" IS NOT NULL) AS "GenderReview", COALESCE(me."Name", '') AS "MyName",
               m."Status" AS "MyMember", COALESCE(m."InviteExpiresAt" > now(), FALSE) AS "MyInviteLive",
               EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."RequesterId" = @me
                       AND r."Status" = '{JoinRequestStatuses.Waiting}') AS "MyWaiting",
               (SELECT count(*) FROM (SELECT 1 FROM "TripJoinRequests" w WHERE w."TripId" = t."Id"
                  AND w."Status" = '{JoinRequestStatuses.Waiting}' LIMIT {OutingLimits.PendingRequestsMax}) wl)::int AS "Pending",
               (SELECT max(r."DecidedAt") + {Interval(SocialLimits.AskAgainAfter)} FROM "TripJoinRequests" r
                 WHERE r."TripId" = t."Id" AND r."RequesterId" = @me AND r."Status" = '{JoinRequestStatuses.Declined}'
                   AND r."DecidedAt" > now() - {Interval(SocialLimits.AskAgainAfter)}) AS "AskAgainAt"
        FROM "Trips" t
        JOIN "Users" o ON o."Id" = t."OwnerUserId" AND o."IsActive" AND o."RoleId" = {TravellerOnly.SeekerRoleSql}
        JOIN "Users" me ON me."Id" = @me
        LEFT JOIN "UserProfiles" mp ON mp."UserId" = @me
        LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = @me
        WHERE t."InviteCode" = @code AND {OutingSql.Visible("t")} AND t."HiddenByAdminAt" IS NULL
          AND {OutingSql.NotBlocked("t", "@me")} AND {OutingSql.NoBlockWithMembers("t", "@me")}
        """;

    internal const string ReasonGender = "gender";
    internal const string ReasonFull = "full";
    internal const string ReasonClosed = "closed";
    internal const string ReasonRequested = "requested";

    private static readonly string OpenCountSql = $"""
        SELECT count(*)::int AS "Value" FROM "TripJoinRequests" r WHERE r."RequesterId" = @me AND r."Status" = '{JoinRequestStatuses.Waiting}'
        """;

    public async Task<BuddyResult<InvitePreviewDto>> PreviewAsync(Guid me, string? code, CancellationToken ct = default)
    {
        if (!TryCode(code, out var c)) return Fail<InvitePreviewDto>(SocialErrorTypes.TripNotFound);
        var s = await CodeStateAsync(me, c, ct);
        var d = Decide(s, me);
        if (d.Joined) return Fail<InvitePreviewDto>(SocialErrorTypes.AlreadyMember, new { tripId = s!.TripId });
        if (d.Error is not null) return Fail<InvitePreviewDto>(d.Error, d.Data);
        var mode = OutingGenderRule.LinkJoinsDirectly(s!.JoinGender) ? InviteRedeemModes.Join : InviteRedeemModes.Request;
        if ((await cards.CardsAsync(me, [s.TripId], ct)).GetValueOrDefault(s.TripId) is not { } card) return Fail<InvitePreviewDto>(SocialErrorTypes.TripNotFound);
        card.MyState = s.MyWaiting ? OutingMyStates.Requested : d.Reason is null ? OutingMyStates.None : OutingMyStates.NotOpen;
        return BuddyResult<InvitePreviewDto>.Success(new InvitePreviewDto
        {
            Outing = card,
            CanRedeem = d.Reason is null,
            RedeemMode = mode,
            Reason = d.Reason,
            About = s.About,
        });
    }

    internal sealed record CodeDecision(string? Error, object? Data, string? Reason, bool Joined = false);

    // Pure: a refusal (one 404 shape), or a reason the redeem button is off (gender, full, closed, requested), or null.
    // A member who is already in (a retried or parallel redeem that committed, even if it used the last use) is Joined.
    internal static CodeDecision Decide(CodeState? s, Guid me)
    {
        if (s is null || !s.MeOk || s.MyMember == TripMemberStatuses.Removed) return new(SocialErrorTypes.TripNotFound, null, null);
        if (s.MyMember == TripMemberStatuses.Joined && s.OwnerUserId != me && s.Visibility != OutingVisibilities.Public)
            return new(null, null, null, Joined: true);
        if (!s.CodeLive) return new(SocialErrorTypes.TripNotFound, null, null);
        if (s.State != OutingStates.Active || !s.NotEnded) return new(SocialErrorTypes.TripNotFound, null, null);
        if (s.Visibility == OutingVisibilities.Public) return new(SocialErrorTypes.UseJoinRequest, new { tripId = s.TripId }, null);
        if (s.OwnerUserId == me || s.MyMember == TripMemberStatuses.Joined) return new(SocialErrorTypes.AlreadyMember, new { tripId = s.TripId }, null);
        if (s.MyWaiting) return new(null, null, ReasonRequested);
        if (!OutingGenderRule.CanJoin(s.JoinGender, s.MyGender, s.GenderReview)) return new(null, null, ReasonGender);
        if (s.LockedAt is not null) return new(null, null, ReasonClosed);
        if (OutingGenderRule.LinkJoinsDirectly(s.JoinGender)) return s.MemberCount >= s.Seats ? new(null, null, ReasonFull) : new(null, null, null);
        // A link request is a join request: the same decline cooldown and the same cap of waiting requests per outing.
        if (s.AskAgainAt is not null) return new(null, null, ReasonClosed);
        if (s.Pending >= OutingLimits.PendingRequestsMax) return new(null, null, ReasonFull);
        return new(null, null, null);
    }

    private static readonly string LinkRequestSql = OutingJoinService.InsertSql;

    // Direct join: ONE conditional UPDATE takes a use of a live code, in the seat transaction.
    private const string TakeUseSql = """
        UPDATE "Trips" t SET "InviteLinkUses" = t."InviteLinkUses" + 1
        WHERE t."Id" = @trip AND t."InviteCode" = @code AND t."InviteLinkUses" < t."Seats" AND t."InviteCodeExpiresAt" > now()
        RETURNING t."InviteLinkUses"::int AS "Value"
        """;

    private const string ReplaySql = """
        SELECT r."Id", r."TripId" FROM "TripJoinRequests" r WHERE r."RequesterId" = @me AND r."ClientRequestId" = @client
        """;

    public async Task<BuddyResult<JoinResultDto>> RedeemAsync(Guid me, RedeemInviteRequest body, CancellationToken ct = default)
    {
        if (!TryCode(body.Code, out var code)) return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
        if (body.ClientRequestId == Guid.Empty) return Fail<JoinResultDto>(SocialErrorTypes.InvalidPlan, new { field = "clientRequestId" });
        var replay = await ReplayAsync(me, body.ClientRequestId, ct);

        var pre = await CodeStateAsync(me, code, ct);
        if (replay is not null) return Replayed(replay, pre?.TripId);
        var first = Decide(pre, me);
        if (first.Joined) return Joined(pre!.TripId);
        if (first.Error is not null) return Fail<JoinResultDto>(first.Error, first.Data);
        if (first.Reason is { } why) return Refused(why, pre!);

        var gate = OutingRateLimits.RedeemGate(pre!.TripId);
        if (!(await limiter.CheckAsync(gate.Key, gate.Max, gate.Window)).IsAllowed) return Fail<JoinResultDto>(SocialErrorTypes.TooManyRequests);

        var tripId = pre.TripId;
        var owner = pre.OwnerUserId!.Value;
        var limits = OutingGenderRule.LinkJoinsDirectly(pre.JoinGender) ? null : await seekerLimits.GetAsync(me, ct);
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockSenderAsync(db, me, c);
            await BuddyLocks.LockPairAsync(db, owner, me, c);
            await BuddyLocks.LockTripAsync(db, tripId, c);
            // A retry that waited on the sender lock behind its first call reads that call's request here, not a 409.
            if (await ReplayAsync(me, body.ClientRequestId, c) is { } raced) return Replayed(raced, tripId);
            var s = await CodeStateAsync(me, code, c);
            var d = Decide(s, me);
            if (d.Joined) return Joined(tripId);
            if (d.Error is not null) return Fail<JoinResultDto>(d.Error, d.Data);
            if (d.Reason is { } reason) return Refused(reason, s!);

            if (!OutingGenderRule.LinkJoinsDirectly(s!.JoinGender))
            {
                var open = (await db.Database.SqlQueryRaw<int>(OpenCountSql, Uuid("me", me)).ToListAsync(c)).First();
                if (open >= limits!.OpenJoinRequests)
                    return Fail<JoinResultDto>(SocialErrorTypes.JoinRequestLimit, new { open, max = limits.OpenJoinRequests, canUpgrade = limits.CanUpgrade });
                var id = (await db.Database.SqlQueryRaw<Guid>(LinkRequestSql, Uuid("trip", tripId), Uuid("owner", owner), Uuid("me", me),
                    Uuid("client", body.ClientRequestId), NullText("note", null), Bool("viaLink", true)).ToListAsync(c)).FirstOrDefault();
                if (id == Guid.Empty) return Fail<JoinResultDto>(SocialErrorTypes.AlreadyRequested);
                await notices.UpsertAsync([new NoticeUpsert(owner, NoticeKinds.JoinRequest, id, me, tripId)], c);
                await notices.PushAsync([OutingPushCopy.JoinRequest(owner, tripId, s.Kind, s.MyName, Now)], c);
                await tx.CommitAsync(c);
                afterCommit.Wake();
                afterCommit.Plan(tripId, OutingLive.Requests, owner, me);
                return BuddyResult<JoinResultDto>.Success(new JoinResultDto { State = OutingJoinStates.Requested, RequestId = id, TripId = tripId });
            }

            if ((await db.Database.SqlQueryRaw<int>(TakeUseSql, Uuid("trip", tripId), Uuid("code", code)).ToListAsync(c)).Count == 0)
                return Fail<JoinResultDto>(SocialErrorTypes.TripNotFound);
            var added = await OutingMemberAdd.AddAsync(db, seats, groupChat, notices, tripId, me, owner, TripJoinedVia.Link, c);
            if (added is null) return Fail<JoinResultDto>(SocialErrorTypes.TripFull);
            await notices.UpsertAsync([new NoticeUpsert(owner, NoticeKinds.LinkJoined, tripId, me)], c);
            await notices.PushAsync([OutingPushCopy.LinkJoined(owner, tripId, s.MyName, Now)], c);
            await tx.CommitAsync(c);
            afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Members, owner, me);
            OutingSeatsFull.Hint(afterCommit, tripId, owner, added.SeatsFullClosed);
            afterCommit.Watchers(tripId, OutingLive.Page);
            return Joined(tripId);
        }, ct, logger));
        if (result.Ok) await afterCommit.FlushAsync(ct);
        return result;
    }

    private async Task<ReplayRow?> ReplayAsync(Guid me, Guid client, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<ReplayRow>(ReplaySql, Uuid("me", me), Uuid("client", client)).ToListAsync(ct)).FirstOrDefault();

    private static BuddyResult<JoinResultDto> Replayed(ReplayRow r, Guid? tripId) => r.TripId == tripId
        ? BuddyResult<JoinResultDto>.Success(new JoinResultDto { State = OutingJoinStates.Requested, RequestId = r.Id, TripId = r.TripId })
        : Fail<JoinResultDto>(SocialErrorTypes.InvalidPlan, new { field = "clientRequestId" });

    private static BuddyResult<JoinResultDto> Joined(Guid tripId)
        => BuddyResult<JoinResultDto>.Success(new JoinResultDto { State = OutingJoinStates.Joined, TripId = tripId });

    private static BuddyResult<JoinResultDto> Refused(string reason, CodeState s) => reason switch
    {
        ReasonGender => Fail<JoinResultDto>(SocialErrorTypes.TripGenderMismatch),
        ReasonFull => Fail<JoinResultDto>(OutingGenderRule.LinkJoinsDirectly(s.JoinGender) ? SocialErrorTypes.TripFull : SocialErrorTypes.TripRequestsFull),
        ReasonRequested => Fail<JoinResultDto>(SocialErrorTypes.AlreadyRequested),
        _ when s.LockedAt is null && s.AskAgainAt is { } at => Fail<JoinResultDto>(SocialErrorTypes.AskAgainLater,
            new { availableAt = Utc(at), retryAfterSeconds = RateLimitRetry.Seconds(Utc(at), DateTime.UtcNow) }),
        _ => Fail<JoinResultDto>(SocialErrorTypes.OutingReadOnly),
    };

    private async Task<CodeState?> CodeStateAsync(Guid me, Guid code, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<CodeState>(CodeStateSql, Uuid("me", me), Uuid("code", code)).ToListAsync(ct)).FirstOrDefault();

    private static BuddyResult<T> Fail<T>(string type, object? data = null) => BuddyResult<T>.Fail(type, data);

    internal sealed class CodeState
    {
        public Guid TripId { get; set; }
        public string Kind { get; set; } = OutingKinds.Plan;
        public string JoinGender { get; set; } = JoinGenders.Anyone;
        public short Seats { get; set; }
        public short MemberCount { get; set; }
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public Guid? OwnerUserId { get; set; }
        public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
        public short InviteLinkUses { get; set; }
        public string About { get; set; } = string.Empty;
        public bool CodeLive { get; set; }
        public bool NotEnded { get; set; }
        public bool MeOk { get; set; }
        public string? MyGender { get; set; }
        public bool GenderReview { get; set; }
        public string MyName { get; set; } = string.Empty;
        public string? MyMember { get; set; }
        public bool MyInviteLive { get; set; }
        public bool MyWaiting { get; set; }
        public int Pending { get; set; }
        public DateTime? AskAgainAt { get; set; }
    }

    private sealed class LinkRow
    {
        public Guid InviteCode { get; set; }
        public DateTime InviteCodeExpiresAt { get; set; }
        public short InviteLinkUses { get; set; }
        public short Seats { get; set; }
        public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
    }

    private sealed class ReplayRow
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
    }
}
