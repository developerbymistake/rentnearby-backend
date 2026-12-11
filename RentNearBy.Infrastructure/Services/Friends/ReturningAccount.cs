using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// A phone that deleted its account and comes back (ARCH 5.20). Runs in the caller's onboarding transaction, after the new
// UserProfiles row is written, and at account creation (no profile yet): a profile's identity must equal the record's (else
// IdentityLocked and the caller rolls back). The record's gender and birth replace the account's. The hold comes
// back, a gender review that was open comes back (only an admin clears it), every stored blocker blocks again, every live
// outing it was banned from bans it again, and for 48 h it cannot reach out (the brake rides the one hold column, which
// SocialSql.GuardAsync and the friend send already refuse on). The creates of the 24 h before the deletion keep counting
// against the daily create cap through CarriedCreatesCte (read by the create statement, nothing is copied). The newest record
// is enough: an account deleted before it had a profile copies the previous record forward (AccountDeletionService.CarryOverSql).
public sealed class ReturningAccount(ApplicationDbContext db) : IReturningAccount
{
    // CTE "carried" for the create cap (param @me): the stored creates of every deletion record of this phone that is younger
    // than 24 h. ix on DeletedAccountRecords.PhoneNumber.
    internal const string CarriedCreatesCte = """
        carried AS (
          SELECT r."CreatesLast24h", r."DeletedAt" FROM "Users" u
          JOIN "DeletedAccountRecords" r ON r."PhoneNumber" = u."PhoneNumber"
          WHERE u."Id" = @me AND r."DeletedAt" > now() - interval '24 hours' AND r."CreatesLast24h" > 0)
        """;

    private const string RecordSql = """
        SELECT r."Gender", r."BirthMonth", r."BirthYear", r."FriendRequestsHeldUntil", r."GenderReviewAt", r."BlockedByUserIds", r."BannedTripIds",
               p."Gender" AS "NowGender", p."BirthMonth" AS "NowBirthMonth", p."BirthYear" AS "NowBirthYear"
        FROM "DeletedAccountRecords" r
        LEFT JOIN "UserProfiles" p ON p."UserId" = @me
        WHERE r."PhoneNumber" = @phone
        ORDER BY r."DeletedAt" DESC
        LIMIT 1
        """;

    // Never shortens a longer hold; the brake is at least ReturningAccountHours from now.
    private static readonly string HoldSql = $"""
        UPDATE "Users" SET "FriendRequestsHeldUntil" =
            GREATEST(COALESCE("FriendRequestsHeldUntil", now()), COALESCE(@held, now()), now() + interval '{OutingLimits.ReturningAccountHours} hours')
        WHERE "Id" = @me
        RETURNING "FriendRequestsHeldUntil" AS "Value"
        """;

    // The record's identity wins over what was typed at creation, so a returning phone is never stuck on another choice.
    private const string IdentitySql = """
        UPDATE "Users" SET "Gender" = @gender, "BirthMonth" = COALESCE(@bm, "BirthMonth"), "BirthYear" = COALESCE(@by, "BirthYear")
        WHERE "Id" = @me
        """;

    // Never clears or moves a review the new profile already has; no profile row yet = nothing (the onboarding call applies it).
    private const string ReviewSql = """
        UPDATE "UserProfiles" SET "GenderReviewAt" = @review WHERE "UserId" = @me AND "GenderReviewAt" IS NULL
        """;

    private const string BlocksSql = """
        INSERT INTO "UserBlocks" ("Id", "BlockerId", "BlockedId", "CreatedAt")
        SELECT gen_random_uuid(), u."Id", @me, now()
        FROM "Users" u WHERE u."Id" = ANY(@blockers) AND u."Id" <> @me
        ON CONFLICT DO NOTHING
        """;

    private static readonly string BansSql = $"""
        INSERT INTO "TripMembers" ("Id", "TripId", "UserId", "Status", "InvitedByUserId", "InvitedAt", "InviteExpiresAt",
                                   "EndedAt", "CreatedAt", "UpdatedAt", "Version", "JoinedVia")
        SELECT gen_random_uuid(), t."Id", @me, '{TripMemberStatuses.Removed}', t."OwnerUserId", now(), now(), now(), now(), now(), 1, 'Invite'
        FROM "Trips" t
        WHERE t."Id" = ANY(@trips) AND t."OwnerUserId" IS NOT NULL AND t."OwnerUserId" <> @me AND {OutingSql.Active("t")}
        ON CONFLICT DO NOTHING
        """;

    public async Task<ReturningAccountResult> ApplyAsync(Guid userId, string phone, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("ReturningAccount.ApplyAsync needs the caller's onboarding transaction.");
        var r = (await db.Database.SqlQueryRaw<RecordRow>(RecordSql, FriendDb.Uuid("me", userId), FriendDb.Text("phone", phone))
            .ToListAsync(ct)).FirstOrDefault();
        if (r is null) return ReturningAccountResult.NotReturning;

        if (r.Gender is not null && r.NowGender is not null
            && (r.Gender != r.NowGender || r.BirthMonth != r.NowBirthMonth || r.BirthYear != r.NowBirthYear))
            return new ReturningAccountResult(SocialErrorTypes.IdentityLocked, null);

        if (r.Gender is not null)
            await db.Database.ExecuteSqlRawAsync(IdentitySql,
                [FriendDb.Uuid("me", userId), FriendDb.Text("gender", r.Gender), Small("bm", r.BirthMonth), Small("by", r.BirthYear)], ct);

        var held = r.FriendRequestsHeldUntil is { } h ? DateTime.SpecifyKind(h, DateTimeKind.Utc) : (DateTime?)null;
        var brake = (await db.Database.SqlQueryRaw<DateTime?>(HoldSql, FriendDb.Uuid("me", userId),
            new Npgsql.NpgsqlParameter("held", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)held ?? DBNull.Value })
            .ToListAsync(ct)).FirstOrDefault();
        if (r.GenderReviewAt is { } review)
            await db.Database.ExecuteSqlRawAsync(ReviewSql, [FriendDb.Uuid("me", userId), FriendDb.At("review", review)], ct);
        if (r.BlockedByUserIds.Length > 0)
            await db.Database.ExecuteSqlRawAsync(BlocksSql, [FriendDb.Uuid("me", userId), FriendDb.Uuids("blockers", r.BlockedByUserIds)], ct);
        if (r.BannedTripIds.Length > 0)
            await db.Database.ExecuteSqlRawAsync(BansSql, [FriendDb.Uuid("me", userId), FriendDb.Uuids("trips", r.BannedTripIds)], ct);
        return new ReturningAccountResult(null, brake is { } b ? DateTime.SpecifyKind(b, DateTimeKind.Utc) : null);
    }

    private static Npgsql.NpgsqlParameter Small(string name, short? value)
        => new(name, NpgsqlTypes.NpgsqlDbType.Smallint) { Value = (object?)value ?? DBNull.Value };

    private sealed class RecordRow
    {
        public string? Gender { get; set; }
        public short? BirthMonth { get; set; }
        public short? BirthYear { get; set; }
        public DateTime? FriendRequestsHeldUntil { get; set; }
        public DateTime? GenderReviewAt { get; set; }
        public Guid[] BlockedByUserIds { get; set; } = [];
        public Guid[] BannedTripIds { get; set; } = [];
        public string? NowGender { get; set; }
        public short? NowBirthMonth { get; set; }
        public short? NowBirthYear { get; set; }
    }
}
