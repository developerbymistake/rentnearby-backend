using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Tests.Face;

// BE-30: the purge schedule is pure.
public class FaceCheckPurgeTests
{
    private static DateTime IstToUtc(int y, int m, int d, int h, int min) => new DateTime(y, m, d, h, min, 0, DateTimeKind.Utc) - IstTime.Offset;

    [Fact]
    public void The_daily_purge_is_due_from_five_ist_once_a_day()
    {
        var today = new DateOnly(2026, 12, 9);
        Assert.False(FaceCheckPurgeService.PurgeDue(IstToUtc(2026, 12, 9, 4, 59), null));
        Assert.True(FaceCheckPurgeService.PurgeDue(IstToUtc(2026, 12, 9, 5, 0), null));
        Assert.True(FaceCheckPurgeService.PurgeDue(IstToUtc(2026, 12, 9, 23, 0), today.AddDays(-1)));
        Assert.False(FaceCheckPurgeService.PurgeDue(IstToUtc(2026, 12, 9, 6, 0), today));
        Assert.True(FaceCheckPurgeService.PurgeDue(IstToUtc(2026, 12, 10, 5, 0), today));
    }

    [Fact]
    public void Retention_is_180_days_and_the_expiry_runs_hourly()
    {
        var now = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(180, FaceCheckPurgeService.RetentionDays);
        Assert.Equal(now.AddDays(-180), FaceCheckPurgeService.Cutoff(now));
        Assert.Equal(TimeSpan.FromHours(1), FaceCheckPurgeService.Tick);
    }

    [Fact]
    public void Frame_sweep_waits_15_minutes_and_runs_every_15_ticks()
    {
        Assert.Equal(15 * 60, FaceCleanupService.FrameGraceSeconds);
        Assert.Equal(15, FaceCleanupService.FrameSweepEveryTicks);
        Assert.Equal(TimeSpan.FromMinutes(1), FaceCleanupService.Tick);
    }
}
