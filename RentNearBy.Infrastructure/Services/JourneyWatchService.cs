using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

// Every 10 min (first pass after 1 min), journeys with TravelDate >= today (IST) and not Completed, only those with work
// (keyset pages to the end, GetWatchedPageAsync):
//   a chosen driver no longer public -> leg unavailable, journey DriverUnavailable
//   the same driver public again     -> leg available, status recomputed
// State only: saved journeys have no screen in the app any more, so nothing is pushed (the journey pushes were removed 2026-12-04).
public class JourneyWatchService(IServiceScopeFactory scopeFactory, ILogger<JourneyWatchService> logger)
    : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private const int Batch = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;
            var repo = sp.GetRequiredService<ISavedJourneyRepository>();
            var db = sp.GetRequiredService<ApplicationDbContext>();

            var now = DateTime.UtcNow;
            var today = JourneyRules.TodayIst(now);

            var changed = 0;
            Guid? after = null;
            do
            {
                if (ct.IsCancellationRequested) break;
                var (journeys, next) = await repo.GetWatchedPageAsync(today, null, after, Batch);
                after = next;
                changed += await PageAsync(journeys, repo, db, now, ct);
                db.ChangeTracker.Clear();
            }
            while (after != null);

            if (changed > 0) logger.LogInformation("journey.watch changed={Changed}", changed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "journey.watch failed");
        }
    }

    private async Task<int> PageAsync(
        IReadOnlyList<SavedJourney> journeys, ISavedJourneyRepository repo, ApplicationDbContext db, DateTime now, CancellationToken ct)
    {
        if (journeys.Count == 0) return 0;
        var taxiIds = journeys
            .SelectMany(j => j.Legs)
            .SelectMany(l => new[] { l.DriverTaxiId, l.Backup1TaxiId ?? Guid.Empty, l.Backup2TaxiId ?? Guid.Empty })
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        var taxis = await repo.LoadTaxisAsync(taxiIds);
        var booked = await BookedLegsAsync(db, journeys, ct);

        var changed = 0;
        foreach (var journey in journeys)
        {
            if (ct.IsCancellationRequested) break;
            if (!Evaluate(journey, taxis, now)) continue;
            journey.Status = JourneyRules.JourneyStatusOf(journey.Legs, booked.GetValueOrDefault(journey.Id));
            journey.UpdatedAt = now;
            try
            {
                await repo.SaveChangesAsync();
                changed++;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Only this journey is skipped: its stale entries leave the tracker, the next pass reads it fresh.
                foreach (var leg in journey.Legs) db.Entry(leg).State = EntityState.Detached;
                db.Entry(journey).State = EntityState.Detached;
                logger.LogInformation("journey.watch concurrent {JourneyId}", journey.Id);
            }
        }
        return changed;
    }

    // Cars of trip journeys with a booked trip row, per journey (one enquiries query per pass).
    private static async Task<Dictionary<Guid, IReadOnlySet<int>>> BookedLegsAsync(
        ApplicationDbContext db, IReadOnlyList<SavedJourney> journeys, CancellationToken ct)
    {
        var tripIds = journeys.Where(j => j.TripId != null).Select(j => j.TripId!.Value).Distinct().ToList();
        if (tripIds.Count == 0) return new Dictionary<Guid, IReadOnlySet<int>>();
        var rows = await db.TripEnquiries.AsNoTracking()
            .Where(e => e.TripId != null && tripIds.Contains(e.TripId.Value) && e.Kind == TripEnquiryKinds.Taxi && e.Day != null
                        && TripEnquiryStatuses.Booked.Contains(e.Status))
            .ToListAsync(ct);
        return rows
            .Select(e => TripEnquiryContexts.Read(e.ContextJson))
            .Where(c => c.JourneyId != null && c.LegIndex != null)
            .GroupBy(c => c.JourneyId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(c => c.LegIndex!.Value).ToHashSet());
    }

    // Applies availability to the legs; returns true when a leg changed.
    internal static bool Evaluate(SavedJourney journey, Dictionary<Guid, JourneyTaxiInfo> taxis, DateTime now)
    {
        var dirty = false;
        foreach (var leg in journey.Legs.OrderBy(l => l.LegIndex))
        {
            var isPublic = taxis.TryGetValue(leg.DriverTaxiId, out var driver) && driver.IsPublic;
            if (isPublic == leg.DriverAvailable) continue;
            leg.DriverAvailable = isPublic;
            leg.UpdatedAt = now;
            dirty = true;
        }
        return dirty;
    }
}
