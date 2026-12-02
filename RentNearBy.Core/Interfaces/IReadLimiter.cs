namespace RentNearBy.Core.Interfaces;

// Fixed-window read counter: ONE Redis command (INCR with EXPIRE on the first hit) per request. The key already
// carries its window bucket (OutingRateLimits.ReadWindowKey); a denied call still counts.
public interface IReadLimiter
{
    Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window);
}
