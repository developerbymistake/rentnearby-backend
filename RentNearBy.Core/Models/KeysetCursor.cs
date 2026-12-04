using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RentNearBy.Core.Models;

// Opaque seek cursor over a (timestamp, id) total order. A list ordered by (At DESC, Id DESC) continues with rows strictly
// after the cursor, so inserts at the head, rows moving to the top and rows removed by the caller never shift a later page.
// Encode / TryDecode: the plain "k1" form of the kept lists. Sign / TryRead: the HMAC-signed form (version byte + page depth)
// of the outing lists; a forged or altered cursor reads as false (400), so a cache key built from it stays bounded.
// SignList / TryReadList: the wider signed form of the paged lists (two numbers + id), bound to one list scope (ListPaging).
public static class KeysetCursor
{
    private const string Version = "k1";
    private const int MaxLength = 120;

    private const byte SignedVersion = 2;
    private const int PayloadLength = 1 + 8 + 16 + 1;
    private const int MacLength = 16;
    private const int SignedLength = PayloadLength + MacLength;
    public const int MinKeyBytes = 32;
    public const int MaxDepth = byte.MaxValue;

    private const byte ListVersion = 3;
    private const int ListPayloadLength = 1 + 8 + 8 + 16 + 1;
    private const int ListSignedLength = ListPayloadLength + MacLength;

    private static byte[] _key = RandomNumberGenerator.GetBytes(MinKeyBytes);

    // Called once at startup with the configured key; until then a per-process key signs (cursors then die with the process).
    public static void UseKey(ReadOnlySpan<byte> key)
    {
        if (key.Length < MinKeyBytes) throw new ArgumentException($"The cursor key needs at least {MinKeyBytes} bytes.", nameof(key));
        _key = key.ToArray();
    }

    public static string Encode(DateTime atUtc, Guid id)
    {
        var raw = $"{Version}|{atUtc.Ticks}|{id:N}";
        return Base64Url(Encoding.UTF8.GetBytes(raw));
    }

    public static string? EncodeLast<T>(IReadOnlyList<T> page, bool hasMore, Func<T, DateTime> at, Func<T, Guid> id)
        => hasMore && page.Count > 0 ? Encode(at(page[^1]), id(page[^1])) : null;

    // A malformed cursor decodes as false.
    public static bool TryDecode(string? cursor, out DateTime atUtc, out Guid id)
    {
        atUtc = default;
        id = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaxLength) return false;
        try
        {
            var parts = Encoding.UTF8.GetString(FromBase64Url(cursor)).Split('|');
            if (parts.Length != 3 || parts[0] != Version) return false;
            if (!long.TryParse(parts[1], out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks) return false;
            if (!Guid.TryParseExact(parts[2], "N", out id)) return false;
            atUtc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (FormatException)
        {
            id = default;
            return false;
        }
    }

    // depth = the page number this cursor opens (2 for the second page); clamped to 1..MaxDepth.
    public static string Sign(DateTime atUtc, Guid id, int depth)
    {
        Span<byte> buffer = stackalloc byte[SignedLength];
        buffer[0] = SignedVersion;
        BinaryPrimitives.WriteInt64BigEndian(buffer[1..9], DateTime.SpecifyKind(atUtc, DateTimeKind.Utc).Ticks);
        id.TryWriteBytes(buffer[9..25]);
        buffer[25] = (byte)Math.Clamp(depth, 1, MaxDepth);
        Mac(buffer[..PayloadLength], buffer[PayloadLength..]);
        return Base64Url(buffer);
    }

    public static bool TryRead(string? cursor, out DateTime atUtc, out Guid id, out int depth)
    {
        atUtc = default;
        id = default;
        depth = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaxLength) return false;
        byte[] bytes;
        try
        {
            bytes = FromBase64Url(cursor);
        }
        catch (FormatException)
        {
            return false;
        }
        if (bytes.Length != SignedLength || bytes[0] != SignedVersion) return false;
        Span<byte> mac = stackalloc byte[MacLength];
        Mac(bytes.AsSpan(0, PayloadLength), mac);
        if (!CryptographicOperations.FixedTimeEquals(mac, bytes.AsSpan(PayloadLength, MacLength))) return false;
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, 8));
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || bytes[25] == 0) return false;
        atUtc = new DateTime(ticks, DateTimeKind.Utc);
        id = new Guid(bytes.AsSpan(9, 16));
        depth = bytes[25];
        return true;
    }

    // list = the cursor scope: the list kind plus every parameter that changes its order or membership. It is MAC input only
    // and is never sent, so a cursor of another list or query reads as false. depth is clamped to 1..MaxDepth and never
    // decides the position (major / minor / id do), so there is no depth limit.
    public static string SignList(string list, long major, long minor, Guid id, int depth)
    {
        Span<byte> buffer = stackalloc byte[ListSignedLength];
        buffer[0] = ListVersion;
        BinaryPrimitives.WriteInt64BigEndian(buffer[1..9], major);
        BinaryPrimitives.WriteInt64BigEndian(buffer[9..17], minor);
        id.TryWriteBytes(buffer[17..33]);
        buffer[33] = (byte)Math.Clamp(depth, 1, MaxDepth);
        ListMac(buffer[..ListPayloadLength], list, buffer[ListPayloadLength..]);
        return Base64Url(buffer);
    }

    public static bool TryReadList(string? cursor, string list, out long major, out long minor, out Guid id, out int depth)
    {
        major = 0;
        minor = 0;
        id = default;
        depth = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaxLength) return false;
        byte[] bytes;
        try
        {
            bytes = FromBase64Url(cursor);
        }
        catch (FormatException)
        {
            return false;
        }
        if (bytes.Length != ListSignedLength || bytes[0] != ListVersion) return false;
        Span<byte> mac = stackalloc byte[MacLength];
        ListMac(bytes.AsSpan(0, ListPayloadLength), list, mac);
        if (!CryptographicOperations.FixedTimeEquals(mac, bytes.AsSpan(ListPayloadLength, MacLength))) return false;
        if (bytes[33] == 0) return false;
        major = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, 8));
        minor = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(9, 8));
        id = new Guid(bytes.AsSpan(17, 16));
        depth = bytes[33];
        return true;
    }

    // The payload has a fixed length, so payload + scope cannot be read two ways.
    private static void ListMac(ReadOnlySpan<byte> payload, string list, Span<byte> destination)
    {
        var input = new byte[payload.Length + Encoding.UTF8.GetByteCount(list)];
        payload.CopyTo(input);
        Encoding.UTF8.GetBytes(list, input.AsSpan(payload.Length));
        Mac(input, destination);
    }

    private static void Mac(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(_key, payload, full);
        full[..MacLength].CopyTo(destination);
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var b64 = text.Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        return Convert.FromBase64String(b64);
    }
}
