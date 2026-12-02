using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.AdminOps;

// The nightly seat audit: 03:20 IST, keyset over active outings, read only (never writes the counter).
public class SeatAuditTests
{
    [Fact]
    public void Runs_at_three_twenty_ist_next()
    {
        var before = IstTime.AtUtc(new DateOnly(2026, 12, 2), 3, 0);
        Assert.Equal(IstTime.AtUtc(new DateOnly(2026, 12, 2), 3, 20), OutingSeatAuditJob.NextRunUtc(before));
        var after = IstTime.AtUtc(new DateOnly(2026, 12, 2), 3, 20);
        Assert.Equal(IstTime.AtUtc(new DateOnly(2026, 12, 3), 3, 20), OutingSeatAuditJob.NextRunUtc(after));
    }

    [Fact]
    public void Batch_is_keyset_and_read_only()
    {
        var sql = OutingSeatAuditJob.BatchSql;
        Assert.Contains("t.\"Id\" > @after", sql);
        Assert.Contains("ORDER BY t.\"Id\" LIMIT @take", sql);
        Assert.DoesNotContain("UPDATE", sql);
        Assert.DoesNotContain("OFFSET", sql);
    }

    [Fact]
    public void Drift_event_is_7201()
    {
        Assert.Equal(7201, OutingMetrics.SeatDrift.Id);
        var metrics = new OutingMetrics();
        metrics.SeatAudit(2, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, metrics.Snapshot().LastSeatDrift);
    }
}
