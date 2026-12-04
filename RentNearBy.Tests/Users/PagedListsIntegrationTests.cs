using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Subscription;
using RentNearBy.Tests.Support.Owner;

namespace RentNearBy.Tests.Users;

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. The real keyset statements of reports and jobs.
public class PagedListsIntegrationTests(TestDatabase db) : StayLifecycleDbBase(db)
{
    [IntegrationFact]
    public async Task Reports_of_one_listing_walk_45_rows_with_equal_times()
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        var reason = new ReportReason { Id = Guid.NewGuid(), Name = $"Paging {Guid.NewGuid():N}"[..20], CreatedAt = now };
        ctx.ReportReasons.Add(reason);
        var listing = Guid.NewGuid();
        var rows = Enumerable.Range(0, 45).Select(i => new ListingReport
        {
            Id = Guid.NewGuid(), ListingId = listing, ListingType = ListingKinds.Stay, ReporterUserId = Guid.NewGuid(),
            ReportedUserId = Guid.NewGuid(), ReasonId = reason.Id, CreatedAt = now.AddMinutes(-(i / 3)),
        }).ToList();
        ctx.ListingReports.AddRange(rows);
        await ctx.SaveChangesAsync();

        var repo = new ListingReportRepository(ctx);
        var seen = new List<Guid>();
        DateTime? at = null;
        Guid? last = null;
        for (var page = 0; page < 5; page++)
        {
            var read = await repo.GetForListingAfterAsync(listing, ListingKinds.Stay, at, last, 21);
            var shown = read.Take(20).ToList();
            seen.AddRange(shown.Select(r => r.Id));
            if (read.Count <= 20) break;
            at = shown[^1].CreatedAt;
            last = shown[^1].Id;
        }
        Assert.Equal(45, seen.Count);
        Assert.Equal(rows.Select(r => r.Id).OrderBy(x => x), seen.OrderBy(x => x));
    }

    [IntegrationFact]
    public async Task Owner_jobs_walk_active_then_inactive_then_closed()
    {
        OwnerSeed.OwnerRow owner;
        await using (var ctx = CreateContext()) owner = await OwnerSeed.StayOwnerAsync(ctx);
        var jobs = await SeedJobsAsync(owner, 45);
        await using var c = CreateContext();
        // 5 stay Active, 15 become Inactive, 25 Closed.
        foreach (var (job, i) in jobs.Select((j, i) => (j, i)))
        {
            var tracked = await c.StayJobs.FindAsync(job.Id);
            tracked!.Status = i < 5 ? StayJobStatuses.Active : i < 20 ? StayJobStatuses.Inactive : StayJobStatuses.Closed;
        }
        await c.SaveChangesAsync();

        var repo = new StayJobRepository(c);
        var seen = new List<(Guid Id, string Status)>();
        int? rank = null;
        DateTime? at = null;
        Guid? last = null;
        for (var page = 0; page < 5; page++)
        {
            var read = await repo.GetOwnerPageAsync(owner.UserId, rank, at, last, 21);
            var shown = read.Take(20).ToList();
            seen.AddRange(shown.Select(j => (j.Id, j.Status)));
            if (read.Count <= 20) break;
            rank = Array.IndexOf(StayJobRepository.OwnerListOrder, shown[^1].Status);
            at = shown[^1].CreatedAt;
            last = shown[^1].Id;
        }
        Assert.Equal(45, seen.Select(s => s.Id).Distinct().Count());
        Assert.Equal(45, seen.Count);
        var ranks = seen.Select(s => Array.IndexOf(StayJobRepository.OwnerListOrder, s.Status)).ToList();
        Assert.Equal(ranks.OrderBy(r => r), ranks);
    }

    [IntegrationFact]
    public async Task The_stay_list_statement_orders_like_the_band_rank_and_pages_without_repeat()
    {
        await using var ctx = CreateContext();
        var mine = new List<Guid>();
        for (var i = 0; i < 25; i++)
        {
            var owner = await OwnerSeed.StayOwnerAsync(ctx);
            var stay = await ctx.StayListings.FindAsync(owner.ListingId);
            // A point of its own far from every other test's stays; two share each distance, ranks differ.
            stay!.Latitude = 11.0000m + (i / 2) * 0.0100m;
            stay.Longitude = 71.0000m;
            stay.PriorityRank = (short)(i % 3);
            mine.Add(owner.ListingId);
        }
        await ctx.SaveChangesAsync();

        var repo = new StayListingRepository(ctx);
        var seen = new List<Core.Interfaces.StayListRow>();
        Core.Interfaces.StayListPosition? after = null;
        for (var page = 0; page < 20; page++)
        {
            var read = await repo.GetNearbyListPageAsync(11.0, 71.0, 50, null, null, 6, after);
            var shown = read.Take(5).ToList();
            seen.AddRange(shown);
            if (read.Count <= 5) break;
            after = shown[^1].Position;
        }
        var ids = seen.Select(r => r.Position.Id).Where(mine.Contains).ToList();
        Assert.Equal(25, ids.Distinct().Count());
        Assert.Equal(25, ids.Count);
        var expected = StayBandRank.Order(seen.Select(r => r.Item!)).Select(s => s.Id);
        Assert.Equal(expected, seen.Select(r => r.Position.Id));
    }
}
