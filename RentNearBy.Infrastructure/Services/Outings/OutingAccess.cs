using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// Typed parameters of the outing statements.
public static class OutingParams
{
    public static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    public static NpgsqlParameter NullUuid(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = (object?)value ?? DBNull.Value };

    public static NpgsqlParameter Uuids(string name, IReadOnlyCollection<Guid> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values.ToArray() };

    public static NpgsqlParameter Text(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };

    public static NpgsqlParameter NullText(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    public static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    public static NpgsqlParameter NullShort(string name, int? value)
        => new(name, NpgsqlDbType.Smallint) { Value = value is { } v ? (short)v : DBNull.Value };

    public static NpgsqlParameter Date(string name, DateOnly value) => new(name, NpgsqlDbType.Date) { Value = value };

    public static NpgsqlParameter NullDate(string name, DateOnly? value) => new(name, NpgsqlDbType.Date) { Value = (object?)value ?? DBNull.Value };

    public static NpgsqlParameter At(string name, DateTime value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

    public static NpgsqlParameter NullAt(string name, DateTime? value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : DBNull.Value };

    public static NpgsqlParameter NullDouble(string name, double? value) => new(name, NpgsqlDbType.Double) { Value = (object?)value ?? DBNull.Value };

    public static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}

// What the access decision reads about one (caller, outing) pair. Every column comes from OutingSql / FriendSql fragments.
public sealed class OutingAccessFacts
{
    public Guid? OwnerUserId { get; set; }
    public string Visibility { get; set; } = OutingVisibilities.InviteOnly;
    public string State { get; set; } = OutingStates.Deleted;
    public bool Hidden { get; set; }
    public bool Locked { get; set; }
    public bool LivePublic { get; set; }
    public bool IsOwner { get; set; }
    public bool IsJoined { get; set; }
    public bool IsInvitee { get; set; }
    public bool FriendOfOwner { get; set; }
    public bool NotBlocked { get; set; }
    public bool NoBlockWithMembers { get; set; }
    public bool OwnerActive { get; set; }
}

// IOutingAccess: the ONLY role decision (ARCHITECTURE 5.17). One statement; None always means 404 TripNotFound.
public sealed class OutingAccessGate(ApplicationDbContext db) : IOutingAccess
{
    // The owner is an active traveller (alias o = LEFT JOIN "Users" on the owner).
    public static readonly string OwnerActiveSql = $"""COALESCE(o."IsActive" AND o."RoleId" = {TravellerOnly.SeekerRoleSql}, false)""";

    // Decide for a caller who is not the owner, a Joined member or an invitee (a requester), as SQL over t / o for @me.
    public static readonly string VisitorSeesSql = $"""
        (t."HiddenByAdminAt" IS NULL AND {OwnerActiveSql} AND {OutingSql.NotBlocked("t", "@me")}
         AND {OutingSql.NoBlockWithMembers("t", "@me")}
         AND ({OutingSql.LivePublic("t")}
              OR (t."Visibility" = '{OutingVisibilities.Friends}' AND {FriendSql.AreFriends("t.\"OwnerUserId\"", "@me")})))
        """;

    // Columns of OutingAccessFacts over alias t (the Trips row) and o (LEFT JOIN "Users" on the owner), for @me.
    public static readonly string FactsColumns = $"""
        t."OwnerUserId", t."Visibility", t."State",
        (t."HiddenByAdminAt" IS NOT NULL) AS "Hidden", (t."LockedAt" IS NOT NULL) AS "Locked",
        {OutingSql.LivePublic("t")} AS "LivePublic",
        COALESCE({OutingSql.IsOwner("t", "@me")}, false) AS "IsOwner",
        {OutingSql.IsJoined("t", "@me")} AS "IsJoined",
        {OutingSql.IsInvitee("t", "@me")} AS "IsInvitee",
        {FriendSql.AreFriends("t.\"OwnerUserId\"", "@me")} AS "FriendOfOwner",
        {OutingSql.NotBlocked("t", "@me")} AS "NotBlocked",
        {OutingSql.NoBlockWithMembers("t", "@me")} AS "NoBlockWithMembers",
        {OwnerActiveSql} AS "OwnerActive"
        """;

    private static readonly string FactsSql = $"""
        SELECT {FactsColumns}
        FROM "Trips" t
        LEFT JOIN "Users" o ON o."Id" = t."OwnerUserId"
        WHERE t."Id" = @trip
        """;

    // Owner and Joined read a hidden outing (banner); an invitee needs no block with the owner; a visitor also needs no block
    // with any Joined member and, on a public outing, the live public predicate. Friends visibility = a friend of the owner.
    public static OutingAccess Decide(OutingAccessFacts? f)
    {
        if (f is null || f.OwnerUserId is null || f.State == OutingStates.Deleted) return OutingAccess.NotVisible;
        if (f.IsOwner) return Access(f, OutingRole.Owner);
        if (f.IsJoined) return Access(f, OutingRole.Joined);
        if (f.Hidden || !f.OwnerActive || !f.NotBlocked) return OutingAccess.NotVisible;
        if (f.IsInvitee) return Access(f, OutingRole.Invitee);
        if (!f.NoBlockWithMembers) return OutingAccess.NotVisible;
        var caller = f.FriendOfOwner ? OutingCaller.Friend : OutingCaller.Stranger;
        if (OutingAccessMatrix.RoleOf(caller, f.Visibility) != OutingRole.Visitor) return OutingAccess.NotVisible;
        if (f.Visibility == OutingVisibilities.Public && !f.LivePublic) return OutingAccess.NotVisible;
        return Access(f, OutingRole.Visitor);
    }

    private static OutingAccess Access(OutingAccessFacts f, OutingRole role)
        => new(role, f.FriendOfOwner, f.Visibility, f.Hidden, f.Locked, f.State);

    public async Task<OutingAccess> ReadAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<OutingAccessFacts>(FactsSql, OutingParams.Uuid("me", me), OutingParams.Uuid("trip", tripId))
            .ToListAsync(ct);
        return Decide(rows.Count == 0 ? null : rows[0]);
    }

    public async Task<OutingRole> RoleAsync(Guid me, Guid tripId, CancellationToken ct = default)
        => (await ReadAsync(me, tripId, ct)).Role;

    public async Task<bool> CanSeeAsync(Guid me, Guid tripId, CancellationToken ct = default)
        => (await ReadAsync(me, tripId, ct)).CanSee;
}
