using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Buddy.Be2;

// Members, the banned list, remove (= ban), unban and leave (06 section 6.1). The owner is the admin row; Seats caps the members
// (IOutingSeats is the only writer of MemberCount). Lock order: trip row -> TripMembers -> IOutingSeats -> chat -> notices.
public sealed class TripMemberService(
    ApplicationDbContext db, IOutingAccess access, IOutingSeats seats, IOutingNotices outingNotices, IFriendRelationReader friends,
    ITripMoneyCards money, INoticeWriter notices, ITripGroupChat groupChat, SocialAfterCommit afterCommit,
    IPaymentFeatureReader payment, IOutingWatch watch, TimeProvider clock, ILogger<TripMemberService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private const string Traveller = "Traveller";
    public const string OwnerVia = "Owner";

    // ------------------------------------------------------------------ members (owner and Joined members)

    private static readonly string OwnerRowSql = $"""
        SELECT t."CreatedAt" AS "JoinedAt", '{OwnerVia}' AS "JoinedVia", NULL::uuid AS "MemberId",
               {BlockedEitherWay("@me", "t.\"OwnerUserId\"")} AS "Blocked", {OutingPeople.Columns("u", "p")},
               (u."FaceStatus" = '{FaceStatuses.Verified}') AS "Verified"
        FROM "Trips" t JOIN "Users" u ON u."Id" = t."OwnerUserId" LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE t."Id" = @trip
        """;

    // Keyset 30 over (JoinedAt, Id); a co-member in a block with the caller stays in the list as "Traveller".
    private static readonly string MembersSql = $"""
        SELECT m."JoinedAt", m."JoinedVia", m."Id" AS "MemberId", {BlockedEitherWay("@me", "m.\"UserId\"")} AS "Blocked",
               {OutingPeople.Columns("u", "p")}, (u."FaceStatus" = '{FaceStatuses.Verified}') AS "Verified"
        FROM "TripMembers" m
        JOIN "Users" u ON u."Id" = m."UserId"
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}'
          AND (@first OR (m."JoinedAt", m."Id") > (@at, @id))
        ORDER BY m."JoinedAt", m."Id"
        LIMIT @take
        """;

    public async Task<BuddyResult<PageDto<MemberRowDto>>> MembersAsync(
        Guid tripId, Guid me, (DateTime At, Guid Id, int Depth)? cursor, int limit, CancellationToken ct = default)
    {
        var role = await access.RoleAsync(me, tripId, ct);
        if (role is not (OutingRole.Owner or OutingRole.Joined)) return Fail<PageDto<MemberRowDto>>(SocialErrorTypes.TripNotFound);
        var rows = new List<MemberRow>();
        if (cursor is null) rows.AddRange(await db.Database.SqlQueryRaw<MemberRow>(OwnerRowSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct));
        var members = await db.Database.SqlQueryRaw<MemberRow>(MembersSql, Uuid("me", me), Uuid("trip", tripId), Bool("first", cursor is null),
            At("at", cursor?.At ?? DateTime.UtcNow), Uuid("id", cursor?.Id ?? Guid.Empty), Int("take", limit + 1)).ToListAsync(ct);
        var page = members.Take(limit).ToList();
        rows.AddRange(page);
        var visible = rows.Where(r => !r.Blocked).Select(r => r.PUserId).Where(id => id != me).Distinct().ToList();
        var states = visible.Count > 0 ? await friends.ForManyAsync(me, visible, ct) : new Dictionary<Guid, FriendStateDto>();
        var paymentOn = (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst(Now);
        var last = page.LastOrDefault();
        return BuddyResult<PageDto<MemberRowDto>>.Success(new PageDto<MemberRowDto>
        {
            Items = rows.Select(r => ToRow(r, me, states, today, paymentOn)).ToList(),
            NextCursor = members.Count > limit && last is not null && last.MemberId is { } lastId && last.JoinedAt is { } at
                ? KeysetCursor.Sign(at, lastId, (cursor?.Depth ?? 1) + 1)
                : null,
        });
    }

    internal static MemberRowDto ToRow(MemberRow r, Guid me, IReadOnlyDictionary<Guid, FriendStateDto> states, DateOnly todayIst, bool paymentOn)
    {
        var role = r.JoinedVia == OwnerVia ? OutingMemberRoles.Admin : OutingMemberRoles.Member;
        if (r.Blocked)
            return new MemberRowDto
            {
                Name = Traveller, Initial = SocialRules.Initial(Traveller), Role = role, JoinedVia = r.JoinedVia,
                Friend = new FriendStateDto { State = FriendStates.None },
            };
        var person = OutingPeople.Lite(r, todayIst, paymentOn);
        return new MemberRowDto
        {
            UserId = r.PUserId,
            Name = person.Name,
            PhotoUrl = person.PhotoUrl,
            Initial = person.Initial,
            Role = role,
            JoinedVia = r.JoinedVia,
            Friend = r.PUserId == me ? new FriendStateDto { State = FriendStates.Self } : states.GetValueOrDefault(r.PUserId) ?? new FriendStateDto { State = FriendStates.None },
            Age = person.Age,
            HomeCity = person.HomeCity,
            Verified = r.Verified,
        };
    }

    // ------------------------------------------------------------------ banned list and unban (owner)

    private static readonly string BannedSql = $"""
        SELECT m."Id" AS "MemberId", COALESCE(m."EndedAt", m."UpdatedAt") AS "RemovedAt", {OutingPeople.Columns("u", "p")}
        FROM "TripMembers" m
        JOIN "Trips" t ON t."Id" = m."TripId" AND t."OwnerUserId" = @me
        JOIN "Users" u ON u."Id" = m."UserId"
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Removed}'
          AND (@first OR (COALESCE(m."EndedAt", m."UpdatedAt"), m."Id") < (@at, @id))
        ORDER BY COALESCE(m."EndedAt", m."UpdatedAt") DESC, m."Id" DESC
        LIMIT @take
        """;

    private static readonly string OwnsSql = $"""
        SELECT 1 AS "Value" FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
        """;

    public async Task<BuddyResult<PageDto<BannedMemberDto>>> BannedAsync(
        Guid tripId, Guid me, (DateTime At, Guid Id, int Depth)? cursor, int limit, CancellationToken ct = default)
    {
        if ((await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return Fail<PageDto<BannedMemberDto>>(SocialErrorTypes.TripNotFound);
        var rows = await db.Database.SqlQueryRaw<BannedRow>(BannedSql, Uuid("me", me), Uuid("trip", tripId), Bool("first", cursor is null),
            At("at", cursor?.At ?? DateTime.UtcNow), Uuid("id", cursor?.Id ?? Guid.Empty), Int("take", limit + 1)).ToListAsync(ct);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst(Now);
        var page = rows.Take(limit).ToList();
        var last = page.LastOrDefault();
        return BuddyResult<PageDto<BannedMemberDto>>.Success(new PageDto<BannedMemberDto>
        {
            Items = page.Select(r => new BannedMemberDto { Person = OutingPeople.Lite(r, today, paymentOn), RemovedAt = Utc(r.RemovedAt) }).ToList(),
            NextCursor = rows.Count > limit && last is not null ? KeysetCursor.Sign(last.RemovedAt, last.MemberId, (cursor?.Depth ?? 1) + 1) : null,
        });
    }

    private static readonly string UnbanSql = $"""
        UPDATE "TripMembers" m SET "Status" = '{TripMemberStatuses.Unbanned}', "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."TripId" = @trip AND m."UserId" = @user AND m."Status" = '{TripMemberStatuses.Removed}'
          AND EXISTS (SELECT 1 FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me)
        """;

    // Idempotent: the person may ask or be invited again.
    public async Task<BuddyResult<TripStatusDto>> UnbanAsync(Guid tripId, Guid me, Guid userId, CancellationToken ct = default)
    {
        if ((await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", me), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return Fail<TripStatusDto>(SocialErrorTypes.TripNotFound);
        await db.Database.ExecuteSqlRawAsync(UnbanSql, [Uuid("trip", tripId), Uuid("user", userId), Uuid("me", me)], ct);
        return BuddyResult<TripStatusDto>.Success(new TripStatusDto { Status = TripMemberStatuses.Unbanned });
    }

    // ------------------------------------------------------------------ remove (= ban) and leave

    private static readonly string LockOwnedSql = $"""
        SELECT t."Kind", t."OwnerUserId" FROM "Trips" t WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Visible("t")}
        FOR NO KEY UPDATE
        """;

    private static readonly string LockAnySql = $"""
        SELECT t."Kind", t."OwnerUserId" FROM "Trips" t WHERE t."Id" = @trip AND {OutingSql.Visible("t")}
        FOR NO KEY UPDATE
        """;

    private static readonly string RemoveSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Removed}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = "Version" + 1
        WHERE "TripId" = @trip AND "UserId" = @user AND "Status" = '{TripMemberStatuses.Joined}'
        RETURNING "JoinedVia" AS "Value"
        """;

    private static readonly string LeaveSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Left}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = "Version" + 1
        WHERE "TripId" = @trip AND "UserId" = @user AND "Status" = '{TripMemberStatuses.Joined}'
        """;

    private const string MemberStatusSql = """
        SELECT "Status" AS "Value" FROM "TripMembers" WHERE "TripId" = @trip AND "UserId" = @user
        """;

    private const string ShareCountSql = """
        SELECT count(*)::int AS "Value" FROM "TripExpenseShares" WHERE "TripId" = @trip AND "UserId" = @user
        """;

    // Allowed on a locked outing (the owner frees seats). A removed member cannot ask, be invited or use the link again until unbanned.
    public async Task<BuddyResult<TripRemovedDto>> RemoveAsync(Guid tripId, Guid ownerId, Guid userId, CancellationToken ct = default)
    {
        if (userId == ownerId) return Fail<TripRemovedDto>(SocialErrorTypes.NotAllowed);
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var trip = (await db.Database.SqlQueryRaw<TripRow>(LockOwnedSql, Uuid("trip", tripId), Uuid("me", ownerId)).ToListAsync(c)).FirstOrDefault();
            if (trip is null) return Fail<TripRemovedDto>(SocialErrorTypes.TripNotFound);
            var via = (await db.Database.SqlQueryRaw<string>(RemoveSql, Uuid("trip", tripId), Uuid("user", userId)).ToListAsync(c)).FirstOrDefault();
            if (via is null) return Fail<TripRemovedDto>(BuddyErrorTypes.NotOnTrip);
            await seats.GiveBackAsync(tripId, c);
            if (via == TripJoinedVia.Link) await OutingInviteLinkService.RotateAfterRemoveAsync(db, tripId, c);
            var shares = (await db.Database.SqlQueryRaw<int>(ShareCountSql, Uuid("trip", tripId), Uuid("user", userId)).ToListAsync(c)).FirstOrDefault();
            await ExpenseRequestCleanup.DropForMemberAsync(db, userId, [tripId], c);
            await groupChat.OnMemberGoneAsync(tripId, userId, ChatLockReasons.Removed, c);
            await outingNotices.NeutraliseAsync(userId, tripId, c);
            await notices.UpsertAsync([new NoticeUpsert(userId, NoticeKinds.MemberRemoved, tripId, ownerId)], c);
            await notices.PushAsync([OutingPushCopy.Removed(userId, tripId, trip.Kind, Now)], c);
            await tx.CommitAsync(c);
            afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Members, ownerId, userId);
            afterCommit.Watchers(tripId, OutingLive.Page);
            return BuddyResult<TripRemovedDto>.Success(new TripRemovedDto { Status = TripMemberStatuses.Removed, SharesExpenses = shares });
        }, ct, logger));
        if (result.Ok)
        {
            await afterCommit.FlushAsync(ct);
            await watch.EndAsync(userId, tripId, ct);
        }
        return result;
    }

    // A Joined member leaves (the owner deletes instead: 404 for him). Idempotent for a Former caller. The owner is told once,
    // only by the call that really ended the membership (inbox row + push in the same transaction).
    public async Task<BuddyResult<TripLeftDto>> LeaveAsync(Guid tripId, Guid me, CancellationToken ct = default)
    {
        Guid owner = default;
        var told = false;
        var left = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            afterCommit.Clear();
            told = false;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var trip = (await db.Database.SqlQueryRaw<TripRow>(LockAnySql, Uuid("trip", tripId)).ToListAsync(c)).FirstOrDefault();
            if (trip?.OwnerUserId is not { } o || o == me) return Fail<bool>(SocialErrorTypes.TripNotFound);
            owner = o;
            var changed = await db.Database.ExecuteSqlRawAsync(LeaveSql, [Uuid("trip", tripId), Uuid("user", me)], c);
            if (changed > 0)
            {
                await seats.GiveBackAsync(tripId, c);
                await ExpenseRequestCleanup.DropForMemberAsync(db, me, [tripId], c);
                await groupChat.OnMemberGoneAsync(tripId, me, c);
                await outingNotices.NeutraliseAsync(me, tripId, c);
                var name = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).FirstOrDefaultAsync(c);
                await InboxPush.WriteOnceAsync(db, [InboxPushCopy.MemberLeft(o, tripId, me, trip.Kind, name, Now)], c);
                told = true;
            }
            else
            {
                var status = (await db.Database.SqlQueryRaw<string>(MemberStatusSql, Uuid("trip", tripId), Uuid("user", me)).ToListAsync(c)).FirstOrDefault();
                if (status is not (TripMemberStatuses.Left or TripMemberStatuses.Removed)) return Fail<bool>(SocialErrorTypes.TripNotFound);
            }
            await tx.CommitAsync(c);
            if (told) afterCommit.Wake();
            afterCommit.Plan(tripId, OutingLive.Members, o, me);
            afterCommit.Watchers(tripId, OutingLive.Page);
            return BuddyResult<bool>.Success(true);
        }, ct, logger));
        if (!left.Ok) return Fail<TripLeftDto>(left.ErrorType!, left.ErrorData);
        await afterCommit.FlushAsync(ct);
        await watch.EndAsync(me, tripId, ct);
        var standing = (await money.GetStandingsAsync([tripId], me, ct)).GetValueOrDefault(tripId);
        return BuddyResult<TripLeftDto>.Success(new TripLeftDto { Status = TripMemberStatuses.Left, HasShare = standing?.HasShare ?? false });
    }

    // Before a remove: how many expense shares the member holds (the confirm dialog warns). Owner only.
    public async Task<BuddyResult<TripCountDto>> ExpenseCountAsync(Guid tripId, Guid ownerId, Guid userId, CancellationToken ct = default)
    {
        if ((await db.Database.SqlQueryRaw<int>(OwnsSql, Uuid("me", ownerId), Uuid("trip", tripId)).ToListAsync(ct)).Count == 0)
            return Fail<TripCountDto>(SocialErrorTypes.TripNotFound);
        var count = (await db.Database.SqlQueryRaw<int>(ShareCountSql, Uuid("trip", tripId), Uuid("user", userId)).ToListAsync(ct)).FirstOrDefault();
        return BuddyResult<TripCountDto>.Success(new TripCountDto { Count = count });
    }

    private static BuddyResult<T> Fail<T>(string type, object? data = null) => BuddyResult<T>.Fail(type, data);

    internal sealed class MemberRow : OutingPersonCols
    {
        public DateTime? JoinedAt { get; set; }
        public string JoinedVia { get; set; } = string.Empty;
        public Guid? MemberId { get; set; }
        public bool Blocked { get; set; }
        public bool Verified { get; set; }
    }

    private sealed class BannedRow : OutingPersonCols
    {
        public Guid MemberId { get; set; }
        public DateTime RemovedAt { get; set; }
    }

    private sealed class TripRow
    {
        public string Kind { get; set; } = OutingKinds.Plan;
        public Guid? OwnerUserId { get; set; }
    }
}
