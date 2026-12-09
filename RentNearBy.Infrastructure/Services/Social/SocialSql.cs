using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Social;

// Parameters, shared SQL fragments and the people projections of the social services.
public static class SocialSql
{
    public static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    public static NpgsqlParameter NullUuid(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = (object?)value ?? DBNull.Value };

    public static NpgsqlParameter Uuids(string name, IReadOnlyCollection<Guid> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values.ToArray() };

    public static NpgsqlParameter Text(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };

    public static NpgsqlParameter NullText(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    public static NpgsqlParameter Texts(string name, IReadOnlyCollection<string> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };

    public static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    public static NpgsqlParameter Long(string name, long value) => new(name, NpgsqlDbType.Bigint) { Value = value };

    public static NpgsqlParameter Bool(string name, bool value) => new(name, NpgsqlDbType.Boolean) { Value = value };

    public static NpgsqlParameter Date(string name, DateOnly value) => new(name, NpgsqlDbType.Date) { Value = value };

    public static NpgsqlParameter At(string name, DateTime value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

    public static NpgsqlParameter Double(string name, double value) => new(name, NpgsqlDbType.Double) { Value = value };

    public static string Interval(TimeSpan span) => $"interval '{span.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds'";

    // Active seeker account (a non-seeker or paused account reads as unknown).
    public static string ActiveSeeker(string alias) => $"""{alias}."IsActive" AND {alias}."RoleId" = {TravellerOnly.SeekerRoleSql}""";

    public static string BlockedEitherWay(string a, string b) =>
        $"""EXISTS (SELECT 1 FROM "UserBlocks" ub WHERE (ub."BlockerId" = {a} AND ub."BlockedId" = {b}) OR (ub."BlockerId" = {b} AND ub."BlockedId" = {a}))""";

    // Contract 2.6: a join request between a and b (either way) is Waiting, or was Declined in the last 30 days, with no Accepted
    // one between them: no new direct chat (403 CannotMessage). One rule for the chat start, the preflight and the profile button.
    public static string JoinBlocks(string a, string b) => $"""
        (EXISTS (SELECT 1 FROM "TripJoinRequests" j
                 WHERE ((j."RequesterId" = {a} AND j."OwnerUserId" = {b}) OR (j."RequesterId" = {b} AND j."OwnerUserId" = {a}))
                   AND (j."Status" = '{JoinRequestStatuses.Waiting}'
                        OR (j."Status" = '{JoinRequestStatuses.Declined}' AND j."DecidedAt" > now() - {Interval(SocialLimits.AskAgainAfter)})))
         AND NOT EXISTS (SELECT 1 FROM "TripJoinRequests" j
                         WHERE ((j."RequesterId" = {a} AND j."OwnerUserId" = {b}) OR (j."RequesterId" = {b} AND j."OwnerUserId" = {a}))
                           AND j."Status" = '{JoinRequestStatuses.Accepted}'))
        """;

    // Spec 25: the caller accepted the CURRENT community guidelines (no profile = not accepted).
    private static readonly string GuidelinesSql = $"""
        SELECT EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me AND p."GuidelinesAcceptedAt" IS NOT NULL
                       AND p."GuidelinesVersion" >= {SocialLimits.GuidelinesVersion}) AS "Value"
        """;

    public static async Task<bool> GuidelinesAcceptedAsync(ApplicationDbContext db, Guid me, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<bool>(GuidelinesSql, Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();

    // Write guard of every social write (403 ProfileRequired / FaceVerifyRequired / SocialOnHold).
    private const string GuardSql = """
        SELECT EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me) AS "HasProfile",
               (SELECT u."FriendRequestsHeldUntil" FROM "Users" u WHERE u."Id" = @me) AS "HeldUntil",
               (SELECT u."FaceStatus" FROM "Users" u WHERE u."Id" = @me) AS "FaceStatus",
               now() AS "Now"
        """;

    public sealed record GuardFail(string Type, object? Data);

    // touchesOther = new outbound contact only (join send, new chat, public outing, link redeem): the hold, the provisional
    // auto-hold and the 48 h returning-account brake all ride FriendRequestsHeldUntil and stop exactly these.
    // requireFace = the photo check gate (join send, link redeem; the caller passes the FACE_GATE switch): not Verified = 403 FaceVerifyRequired.
    public static async Task<GuardFail?> GuardAsync(ApplicationDbContext db, Guid me, bool touchesOther, CancellationToken ct, bool requireFace = false)
    {
        var g = (await db.Database.SqlQueryRaw<GuardRow>(GuardSql, Uuid("me", me)).ToListAsync(ct))[0];
        if (!g.HasProfile) return new GuardFail(SocialErrorTypes.ProfileRequired, null);
        if (requireFace && await FaceGate.RefusalAsync(db, me, g.FaceStatus, ct) is { } face) return face;
        if (touchesOther && g.HeldUntil is { } until && until > g.Now)
            return new GuardFail(SocialErrorTypes.SocialOnHold,
                new { until = DateTime.SpecifyKind(until, DateTimeKind.Utc), retryAfterSeconds = RateLimitRetry.Seconds(until, g.Now) });
        return null;
    }

    private sealed class GuardRow
    {
        public bool HasProfile { get; set; }
        public DateTime? HeldUntil { get; set; }
        public string? FaceStatus { get; set; }
        public DateTime Now { get; set; }
    }

    public static string? Face(string? url) => CloudinaryThumb.Apply(url, CloudinaryThumb.PersonFace);

    public static SocialPersonDto Person(Guid id, string? name, string? username, string? photoUrl, string? homeCity, string? gender) => new()
    {
        UserId = id, Name = name ?? string.Empty, Username = username, Initial = SocialRules.Initial(name),
        PhotoUrl = Face(photoUrl), HomeCity = homeCity, Gender = gender,
    };

    // Travel level of a person block (spec B): the completed trips count and its level, computed here, never stored.
    public static T WithLevel<T>(T person, int completedTrips) where T : SocialPersonDto
    {
        person.CompletedTrips = Math.Max(0, completedTrips);
        person.Level = TravelLevels.Level(completedTrips);
        return person;
    }

    // Escapes LIKE wildcards of user text.
    public static string LikeContains(string q)
        => "%" + q.Trim().ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public static string LikePrefix(string q)
        => q.Trim().ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public static int Clamp(int? limit) => limit is null ? SocialLimits.PageDefault : Math.Clamp(limit.Value, 1, SocialLimits.PageMax);

    public static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
}
