using System.Globalization;
using System.Text.Json;
using RentNearBy.Core.Interfaces;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

// Reverse-geocode answers by rounded point (about 100 m), per district so a border point never reads its neighbour's
// place name. A Redis error or a corrupt value is a miss; a failed lookup (null) is never stored.
public static class ReverseGeocodeCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    public static string Key(Guid districtId, double lat, double lng)
        => string.Create(CultureInfo.InvariantCulture, $"geo:rev:{districtId:N}:{Math.Round(lat, 3):F3}:{Math.Round(lng, 3):F3}");

    public static async Task<ReverseGeocodeResult?> ReadThroughAsync(
        Func<Task<RedisValue>> get, Func<string, Task> set, Func<Task<ReverseGeocodeResult?>> load)
    {
        try
        {
            var value = await get();
            if (value.HasValue && JsonSerializer.Deserialize<ReverseGeocodeResult>(value.ToString()) is { DisplayName: not null } hit)
                return hit;
        }
        catch { }

        var fresh = await load();
        if (fresh is null) return null;
        try { await set(JsonSerializer.Serialize(fresh)); }
        catch { }
        return fresh;
    }
}
