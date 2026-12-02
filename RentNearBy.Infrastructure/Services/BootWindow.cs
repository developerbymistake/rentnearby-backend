using System.Diagnostics;

namespace RentNearBy.Infrastructure.Services;

// The first 60 s after a start: every app reconnects and revalidates at once. A reader that answers a matching
// If-None-Match from a cheap head check does so while this window is open.
public static class BootWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromSeconds(60);
    private static readonly long Started = Stopwatch.GetTimestamp();

    public static bool IsOpen => Stopwatch.GetElapsedTime(Started) < Length;
}
