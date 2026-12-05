using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// Parameters and the shared SQL of the friend services (was Be1Sql). Every fragment is a constant or built from constants.
internal static class FriendDb
{
    public static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    public static NpgsqlParameter Uuids(string name, IReadOnlyCollection<Guid> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values.ToArray() };

    public static NpgsqlParameter Text(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };

    public static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    public static NpgsqlParameter Bool(string name, bool value) => new(name, NpgsqlDbType.Boolean) { Value = value };

    public static NpgsqlParameter At(string name, DateTime value) => new(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

    public static string Days(TimeSpan span) => $"interval '{span.TotalDays.ToString(CultureInfo.InvariantCulture)} days'";

    // A sent request that has not expired. ExpiresAt = CreatedAt + RequestExpiry at the one insert, so the CreatedAt range is
    // the same rows and bounds the scan of ix_friendrequests_from_created.
    public static string SentLive(string alias = "") =>
        $"""{alias}"ExpiresAt" > now() AND {alias}"CreatedAt" > now() - {Days(FriendLimits.RequestExpiry)}""";

    // Open, or silent (declined, or closed by a block of the sender): counts as waiting before ExpiresAt.
    public static string WaitingFilter(string alias = "") =>
        $"""({alias}"Status" = '{FriendRequestStatuses.Pending}' OR {alias}"Status" = '{FriendRequestStatuses.Declined}' OR ({alias}"Status" = '{FriendRequestStatuses.ClosedByBlock}' AND {alias}"BlockedSender"))""";

    // The receiver's FriendRequest and FriendReqWaiting notices go when he has no open request left.
    public static readonly string DeleteRequestNoticesSql = $"""
        DELETE FROM "UserNotices" n
        WHERE n."Kind" IN ('{NoticeKinds.FriendRequest}', '{NoticeKinds.FriendReqWaiting}') AND n."TripId" = '{NoticeKinds.NoTrip}' AND n."UserId" = ANY(@users)
          AND NOT EXISTS (SELECT 1 FROM {FriendSql.FriendRequests} r
                          WHERE r."ToUserId" = n."UserId" AND r."Status" = '{FriendRequestStatuses.Pending}' AND r."ExpiresAt" > now())
        """;

    public static Task DeleteRequestNoticesAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> users, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync(DeleteRequestNoticesSql, [Uuids("users", users)], ct);

    // Both rows of a pair go; FriendCount -1 on each side whose row existed. Returns the users whose count moved.
    public static readonly string DeletePairSql = $"""
        WITH d AS (
          DELETE FROM {FriendSql.Friendships}
          WHERE ("UserId" = @a AND "FriendUserId" = @b) OR ("UserId" = @b AND "FriendUserId" = @a)
          RETURNING "UserId"),
        c AS (
          UPDATE "UserProfiles" p SET "FriendCount" = GREATEST(p."FriendCount" - 1, 0)
          FROM d WHERE p."UserId" = d."UserId"
          RETURNING p."UserId")
        SELECT d."UserId" AS "Value" FROM d
        """;

    // A separate statement after the pair delete on purpose: only a later snapshot sees rows the friend notice job just wrote.
    public static readonly string DeletePairNoticesSql = $"""
        DELETE FROM "UserNotices"
        WHERE "Kind" = '{NoticeKinds.FriendPosted}'
          AND (("UserId" = @a AND "ActorUserId" = @b) OR ("UserId" = @b AND "ActorUserId" = @a))
        """;

    public static async Task<List<Guid>> DeletePairAsync(ApplicationDbContext db, Guid a, Guid b, CancellationToken ct)
    {
        var gone = await db.Database.SqlQueryRaw<Guid>(DeletePairSql, Uuid("a", a), Uuid("b", b)).ToListAsync(ct);
        await db.Database.ExecuteSqlRawAsync(DeletePairNoticesSql, [Uuid("a", a), Uuid("b", b)], ct);
        return gone;
    }

    // ------------------------------------------------------------------ person columns (PersonLiteDto)

    // @plusOn = payment is on (off = nobody is Plus). The badge itself is ActiveLines.PlusBadgeSql (switch AND entitled row).
    public static string PlusSql(string user, string profile)
    {
        var userId = user + ".\"Id\"";
        return "(@plusOn AND " + ActiveLines.PlusBadgeSql(userId, profile) + ")";
    }

    // The person columns every row reads, from a Users alias and a LEFT JOINed UserProfiles alias (a missing user reads empty).
    public static string PersonColumns(string user, string profile) => $"""
        COALESCE({user}."Id", '00000000-0000-0000-0000-000000000000'::uuid) AS "UserId", COALESCE({user}."Name", '') AS "Name",
        {user}."ProfilePhotoUrl" AS "PhotoUrl", COALESCE({user}."CompletedTripsCount", 0) AS "CompletedTrips", {profile}."BirthYear" AS "BirthYear", {profile}."BirthMonth" AS "BirthMonth",
        {profile}."HomeCityName" AS "HomeCity", {profile}."LastActiveDate" AS "LastActiveDate", {PlusSql(user, profile)} AS "Plus"
        """;

    public static PersonLiteDto Person(IPersonColumns r, DateOnly todayIst, string? username = null) => new()
    {
        UserId = r.UserId,
        Name = r.Name,
        PhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonFace),
        Initial = SocialRules.Initial(r.Name),
        Age = r is { BirthYear: { } y, BirthMonth: { } m } ? OutingClock.Age(y, m, todayIst) : null,
        HomeCity = r.HomeCity,
        Level = TravelLevels.Level(r.CompletedTrips),
        Plus = r.Plus,
        ActiveLine = OutingClock.ActiveLine(r.LastActiveDate, todayIst),
        Username = username,
    };

    // A card of a people list: the person + the portrait thumb. Username is never sent in a list.
    public static T PersonCard<T>(IPersonColumns r, DateOnly todayIst) where T : PersonCardDto, new() => new()
    {
        UserId = r.UserId,
        Name = r.Name,
        PhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonFace),
        CardPhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonCard),
        Initial = SocialRules.Initial(r.Name),
        Age = r is { BirthYear: { } y, BirthMonth: { } m } ? OutingClock.Age(y, m, todayIst) : null,
        HomeCity = r.HomeCity,
        Level = TravelLevels.Level(r.CompletedTrips),
        Plus = r.Plus,
        ActiveLine = OutingClock.ActiveLine(r.LastActiveDate, todayIst),
    };

    public static PersonCardDto PersonCard(IPersonColumns r, DateOnly todayIst) => PersonCard<PersonCardDto>(r, todayIst);
}

// The columns of FriendDb.PersonColumns on a row class.
internal interface IPersonColumns
{
    Guid UserId { get; }
    string Name { get; }
    string? PhotoUrl { get; }
    int CompletedTrips { get; }
    short? BirthYear { get; }
    short? BirthMonth { get; }
    string? HomeCity { get; }
    DateOnly? LastActiveDate { get; }
    bool Plus { get; }
}

// Whether anybody can be Plus right now (payment on). One read of the cached flag per request.
public sealed class PlusPlans(IPaymentFeatureReader payment)
{
    private bool? _on;

    public async Task<bool> OnAsync() => _on ??= (await payment.GetAsync()).Enabled;

    public async Task<NpgsqlParameter> ParameterAsync() => FriendDb.Bool("plusOn", await OnAsync());
}
