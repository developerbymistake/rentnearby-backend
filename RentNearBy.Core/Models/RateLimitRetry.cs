namespace RentNearBy.Core.Models;

// Retry-After is whole seconds: a denied call's wait is rounded UP (never 0), so (int)TotalSeconds at a caller is exact
// and a client that honours the header does not retry before the permit is free.
public static class RateLimitRetry
{
    public static TimeSpan WholeSeconds(long retryMs) => TimeSpan.FromSeconds(Math.Max(1L, (Math.Max(0L, retryMs) + 999L) / 1000L));

    // The retryAfterSeconds field of a refusal: whole seconds left on the server clock, rounded up, never 0.
    public static int Seconds(TimeSpan wait) => (int)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, int.MaxValue);

    public static int Seconds(DateTime untilUtc, DateTime nowUtc) => Seconds(untilUtc - nowUtc);

    public static int? Of(object? data) => data?.GetType().GetProperty("retryAfterSeconds")?.GetValue(data) as int?;

    // Data of a rate-limit refusal; a 24 h (or longer) quota is named daily. No known wait = no data.
    public static object? Data(TimeSpan? retryAfter, TimeSpan window)
    {
        if (retryAfter is not { } wait) return null;
        if (window >= TimeSpan.FromHours(24)) return new { scope = "daily", retryAfterSeconds = Seconds(wait) };
        return new { retryAfterSeconds = Seconds(wait) };
    }
}
