using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

// Contract 1.9, legacy leads: a ConfirmedByBoth taxi lead holds its days on the driver's calendar (Auto row), so every save that
// moves a taxi lead into or out of ConfirmedByBoth (confirm, cancel, withdraw, trip delete, timer, listing removal, purge) or
// changes the days of a confirmed one bumps taxis:avail:gen and the key of each moved taxi's district once the change is committed
// (the only bump for legacy leads, the driver confirm included). Rolled back work never bumps.
// Singleton on the pooled context options; per-context state lives in a ConditionalWeakTable. Register both this and Commits.
public sealed class TaxiAvailabilityBumpInterceptor : SaveChangesInterceptor
{
    private static readonly string[] DayProperties =
        [nameof(TripEnquiry.CheckIn), nameof(TripEnquiry.CheckOut), nameof(TripEnquiry.DaysJson)];

    private sealed class State
    {
        public bool Candidate;
        public bool Pending;
        public readonly HashSet<Guid> Districts = [];
    }

    private readonly IConnectionMultiplexer? _redis;
    private readonly ConditionalWeakTable<DbContext, State> _states = new();

    public TaxiAvailabilityBumpInterceptor(IConnectionMultiplexer? redis)
    {
        _redis = redis;
        Commits = new CommitWatcher(this);
    }

    public DbTransactionInterceptor Commits { get; }

    // Pure part, unit tested. originalStatus is the status the row had before this save (null for a new row).
    public static bool MovesAvailability(EntityState state, string kind, string? status, string? originalStatus, Func<string, bool> isModified)
    {
        if (kind != TripEnquiryKinds.Taxi) return false;
        const string confirmed = TripEnquiryStatuses.ConfirmedByBoth;
        return state switch
        {
            EntityState.Added => status == confirmed,
            EntityState.Deleted => originalStatus == confirmed,
            EntityState.Modified => (status == confirmed) != (originalStatus == confirmed)
                || (status == confirmed && DayProperties.Any(isModified)),
            _ => false,
        };
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (Collect(eventData.Context) is { } work) work.Districts.UnionWith(DistrictsQuery(work.Db, work.Listings).ToList());
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Collect(eventData.Context) is { } work)
            work.Districts.UnionWith(await DistrictsQuery(work.Db, work.Listings).ToListAsync(cancellationToken));
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (Saved(eventData.Context)) BumpAsync(eventData.Context).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Saved(eventData.Context)) await BumpAsync(eventData.Context);
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => ClearCandidate(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        ClearCandidate(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => ClearCandidate(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        ClearCandidate(eventData.Context);
        return Task.CompletedTask;
    }

    public static bool HasMove(ApplicationDbContext context) => MovedListingIds(context).Count > 0;

    // SavingChanges runs before EF's own DetectChanges, so each tracked enquiry is detected here (that entity only, not the context).
    public static List<Guid> MovedListingIds(ApplicationDbContext context)
    {
        var moved = new List<Guid>();
        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in tracker.Entries<TripEnquiry>())
            {
                entry.DetectChanges();
                var original = entry.State is EntityState.Modified or EntityState.Deleted
                    ? entry.Property(e => e.Status).OriginalValue
                    : null;
                if (MovesAvailability(entry.State, entry.Entity.Kind, entry.Entity.Status, original, p => entry.Property(p).IsModified))
                    moved.Add(entry.Entity.ListingId);
            }
            return moved.Distinct().ToList();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    // Read before the save (a listing removal deletes the row in the same unit); runs on the save's own connection and transaction.
    public static IQueryable<Guid> DistrictsQuery(ApplicationDbContext db, IReadOnlyCollection<Guid> listingIds)
        => db.TaxiListings.AsNoTracking().Where(t => listingIds.Contains(t.Id) && t.DistrictId != null).Select(t => t.DistrictId!.Value).Distinct();

    public static string[] BumpKeys(IEnumerable<Guid> districts) => ListingCacheKeys.TaxiAvailBumpKeys(districts.Select(d => (Guid?)d));

    private sealed record Work(ApplicationDbContext Db, List<Guid> Listings, HashSet<Guid> Districts);

    private Work? Collect(DbContext? context)
    {
        if (_redis == null || context is not ApplicationDbContext db) return null;
        var moved = MovedListingIds(db);
        if (moved.Count > 0)
        {
            var state = _states.GetValue(context, _ => new State());
            state.Candidate = true;
            return new Work(db, moved, state.Districts);
        }
        if (_states.TryGetValue(context, out var old)) old.Candidate = false;
        return null;
    }

    // True = the save is already committed (no transaction left open), bump now; inside an open transaction it waits for the commit.
    private bool Saved(DbContext? context)
    {
        if (context == null || !_states.TryGetValue(context, out var state) || !state.Candidate) return false;
        state.Candidate = false;
        if (context.Database.CurrentTransaction != null)
        {
            state.Pending = true;
            return false;
        }
        return true;
    }

    private void ClearCandidate(DbContext? context)
    {
        if (context == null || !_states.TryGetValue(context, out var state)) return;
        state.Candidate = false;
        if (!state.Pending) state.Districts.Clear();
    }

    private bool TakePending(DbContext? context)
    {
        if (context == null || !_states.TryGetValue(context, out var state) || !state.Pending) return false;
        state.Pending = false;
        return true;
    }

    private void DropPending(DbContext? context)
    {
        if (context == null || !_states.TryGetValue(context, out var state)) return;
        state.Pending = false;
        state.Districts.Clear();
    }

    private Task BumpAsync(DbContext? context)
    {
        string[] keys = [ListingCacheKeys.TaxiAvailGen];
        if (context != null && _states.TryGetValue(context, out var state))
        {
            keys = BumpKeys(state.Districts);
            state.Districts.Clear();
        }
        return FeedCache.BumpAsync(_redis, keys);
    }

    private sealed class CommitWatcher(TaxiAvailabilityBumpInterceptor owner) : DbTransactionInterceptor
    {
        // A new transaction never inherits a mark left by one that was disposed without a commit.
        public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
        {
            owner.DropPending(eventData.Context);
            return result;
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            owner.DropPending(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (owner.TakePending(eventData.Context)) owner.BumpAsync(eventData.Context).GetAwaiter().GetResult();
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (owner.TakePending(eventData.Context)) await owner.BumpAsync(eventData.Context);
        }

        public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => owner.DropPending(eventData.Context);

        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            owner.DropPending(eventData.Context);
            return Task.CompletedTask;
        }

        public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => owner.DropPending(eventData.Context);

        public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            owner.DropPending(eventData.Context);
            return Task.CompletedTask;
        }
    }
}
