using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RentNearBy.Core.Entities;

namespace RentNearBy.Infrastructure.Services;

// The loginId of the two-step admin login: proof that step 1 (email + password) passed for this admin, valid 10
// minutes. Stateless (admin id + expiry + HMAC), so nothing is stored; it is useless without the one-time code.
public static class AdminLoginTickets
{
    public static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    public const int MaxLength = 120;
    private const string Purpose = "rnb.admin.login.v1";
    private const int BodyBytes = 24;

    public static string Issue(string jwtKey, Guid adminId, DateTime nowUtc)
    {
        Span<byte> body = stackalloc byte[BodyBytes];
        adminId.TryWriteBytes(body);
        BinaryPrimitives.WriteInt64BigEndian(body[16..], new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).Add(Life).ToUnixTimeSeconds());
        return Encode(body) + "." + Encode(Sign(jwtKey, body));
    }

    public static bool TryRead(string jwtKey, string? ticket, DateTime nowUtc, out Guid adminId)
    {
        adminId = Guid.Empty;
        if (string.IsNullOrEmpty(ticket) || ticket.Length > MaxLength) return false;
        var dot = ticket.IndexOf('.');
        if (dot <= 0 || dot == ticket.Length - 1) return false;
        if (!TryDecode(ticket.AsSpan(0, dot), out var body) || body.Length != BodyBytes) return false;
        if (!TryDecode(ticket.AsSpan(dot + 1), out var mac)) return false;
        if (!CryptographicOperations.FixedTimeEquals(mac, Sign(jwtKey, body))) return false;
        var expires = BinaryPrimitives.ReadInt64BigEndian(body.AsSpan(16));
        if (new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds() >= expires) return false;
        adminId = new Guid(body.AsSpan(0, 16));
        return adminId != Guid.Empty;
    }

    private static byte[] Sign(string jwtKey, ReadOnlySpan<byte> body)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwtKey), Encoding.UTF8.GetBytes(Purpose));
        return HMACSHA256.HashData(key, body);
    }

    private static string Encode(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(ReadOnlySpan<char> text, out byte[] bytes)
    {
        bytes = [];
        foreach (var c in text)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        var padded = text.ToString().Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

// Durable lockout of the admin login, in SQL (Admins.FailedLogins / LockedUntil): it survives a Redis flush and a restart.
public static class AdminLoginRules
{
    public const int MaxFailures = 5;
    public const int LockMinutes = 15;

    public const string ReasonPassword = "password";
    public const string ReasonOtp = "one-time code";
    public const string ReasonLocked = "locked";
    public const string ReasonUnknown = "unknown account";
    public const string ReasonInactive = "inactive";

    public static bool IsLocked(Admin admin, DateTime nowUtc) => admin.LockedUntil is { } until && until > nowUtc;

    public static int RetryAfterSeconds(Admin admin, DateTime nowUtc)
        => admin.LockedUntil is { } until ? Math.Max(1, (int)Math.Ceiling((until - nowUtc).TotalSeconds)) : 1;

    // One statement: every SET reads the row as it was, so the fifth failure locks and restarts the count together.
    public static readonly string CountFailureSql = $"""
        UPDATE "Admins" SET
          "LockedUntil" = CASE WHEN "FailedLogins" + 1 >= {MaxFailures} THEN now() + interval '{LockMinutes} minutes' ELSE "LockedUntil" END,
          "FailedLogins" = CASE WHEN "FailedLogins" + 1 >= {MaxFailures} THEN 0 ELSE "FailedLogins" + 1 END
        WHERE "Id" = @id
        """;

    public const string ClearFailuresSql = """
        UPDATE "Admins" SET "FailedLogins" = 0, "LockedUntil" = NULL
        WHERE "Id" = @id AND ("FailedLogins" <> 0 OR "LockedUntil" IS NOT NULL)
        """;
}

// Password reset by a one-time code. It has its own code namespace and its own limits, counted in AdminAuditLog (they
// survive a Redis flush and a restart) and never in Admins.FailedLogins: a stranger who knows the email gets at most
// SendMax guesses per window and can neither lock the login nor replace a login code. A reset never signs anybody in.
public static class AdminResetRules
{
    public const string OtpNamespace = "admin_reset";
    public const int SendMax = 3;
    public const int FailMax = 3;
    public const int WindowHours = 24;

    public const string ReasonSent = "reset code sent";
    public const string ReasonWrongCode = "reset code wrong";
    public const string ReasonDone = "password changed";

    // Taken first in the send transaction, so count + audit row of two parallel sends are serial.
    public const string LockAdminSql = """
        SELECT 1 FROM "Admins" WHERE "Id" = @id FOR UPDATE
        """;

    public static readonly string CountSql = $"""
        SELECT count(*)::int AS "Value" FROM "AdminAuditLog"
        WHERE "AdminId" = @id AND "Action" = @action AND "CreatedAt" > now() - interval '{WindowHours} hours'
        """;
}
