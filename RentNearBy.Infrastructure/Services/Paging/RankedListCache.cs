using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Infrastructure.Services.Paging;

// Build slots are per class: the per-viewer going rankings must never use up the slots of the shared district lists.
public enum RankedBuild { District, Going }

// Ranked lists a page is sliced from (people going, people near). In process only (singleton), never Redis. Every ranking
// statement ends with LIMIT MaxRows: that bounds the memory of one list, not the work of the statement, so the work is
// bounded here the way OutingFeedCache bounds it: single flight per key, a fixed number of builds at once per class, a
// wait of at most BuildWait, then FeedBusyException (429). A build runs in its own DI scope and is never cancelled by the request that
// started it. A list that does not fit the size limit is not stored; the caller still gets it and the next page rebuilds
// and continues by key or anchor, so correctness never depends on the cache.
public sealed class RankedListCache(IServiceScopeFactory scopes, ILogger<RankedListCache> logger, TimeProvider? clock = null) : IDisposable
{
    public const int MaxRows = 50_000;
    public const int SizeLimit = 200_000;
    public const int DistrictBuilds = 2;
    public const int GoingBuilds = 3;
    public static readonly TimeSpan BuildWait = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = SizeLimit });
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _flights = new();
    private readonly SemaphoreSlim _district = new(DistrictBuilds, DistrictBuilds);
    private readonly SemaphoreSlim _going = new(GoingBuilds, GoingBuilds);

    private sealed record Entry(object Rows, DateTimeOffset BuiltAt);

    // key names the list and everything that changes it (viewer, query), and always the same row type. A stored list
    // younger than maxAge is returned as it is; otherwise it is rebuilt and kept for ttl. load gets the build's own
    // service provider (resolve the DbContext from it, never capture the request's).
    public async Task<IReadOnlyList<T>> GetAsync<T>(
        string key, TimeSpan ttl, TimeSpan maxAge, Func<IServiceProvider, CancellationToken, Task<List<T>>> load,
        CancellationToken ct = default, RankedBuild build = RankedBuild.District)
    {
        if (TryPeek<T>(key, maxAge, out var held)) return held;
        var flight = _flights.GetOrAdd(key, k => new Lazy<Task<object>>(() => BuildAsync(k, ttl, load, build)));
        return (IReadOnlyList<T>)await flight.Value.WaitAsync(ct);
    }

    // A stored list younger than maxAge, without ever building one.
    public bool TryPeek<T>(string key, TimeSpan maxAge, out IReadOnlyList<T> rows)
    {
        if (_cache.TryGetValue(key, out Entry? hit) && hit is not null && _clock.GetUtcNow() - hit.BuiltAt < maxAge)
        {
            rows = (IReadOnlyList<T>)hit.Rows;
            return true;
        }
        rows = [];
        return false;
    }

    private async Task<object> BuildAsync<T>(
        string key, TimeSpan ttl, Func<IServiceProvider, CancellationToken, Task<List<T>>> load, RankedBuild build)
    {
        await Task.Yield();
        try
        {
            var slots = build == RankedBuild.Going ? _going : _district;
            if (!await slots.WaitAsync(BuildWait))
            {
                logger.LogWarning("paging.ranked.busy {Build}", build);
                throw new FeedBusyException();
            }
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var watch = Stopwatch.StartNew();
                var rows = await load(scope.ServiceProvider, CancellationToken.None);
                logger.LogInformation("paging.ranked.built {Build} {Rows} {Ms}", build, rows.Count, watch.ElapsedMilliseconds);
                if (rows.Count >= MaxRows) logger.LogWarning("paging.ranked.ceiling {Rows}", rows.Count);
                // Size is rows + 1: an empty list is not free, or user-chosen queries would add entries without bound.
                _cache.Set(key, new Entry(rows, _clock.GetUtcNow()),
                    new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl, Size = rows.Count + 1 });
                return rows;
            }
            finally
            {
                slots.Release();
            }
        }
        finally
        {
            _flights.TryRemove(key, out _);
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
        _district.Dispose();
        _going.Dispose();
    }
}
