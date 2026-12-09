using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceApi;

// Back-pressure input (spec 12.6): one refresh of the capped Queued count per interval however many requests arrive (single flight).
// A failed read keeps the last value (full when there never was one); nothing here lets a request through that the queue could not hold.
public sealed class FaceQueueDepth(IServiceScopeFactory scopes, IOptions<FaceOptions> options, ILogger<FaceQueueDepth> logger, TimeProvider? clock = null) : IFaceQueueDepth
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private long _atTicks;
    private int _depth;
    private bool _everRead;

    public async Task<int> DepthAsync(int cap)
    {
        var ttl = TimeSpan.FromMilliseconds(Math.Max(100, options.Value.QueueDepthCacheMilliseconds));
        if (Fresh(ttl)) return Volatile.Read(ref _depth);
        await _refresh.WaitAsync();
        try
        {
            if (Fresh(ttl)) return Volatile.Read(ref _depth);
            try
            {
                using var scope = scopes.CreateScope();
                Volatile.Write(ref _depth, await scope.ServiceProvider.GetRequiredService<IFaceCheckStore>().QueuedCountAsync(cap));
                _everRead = true;
                Interlocked.Exchange(ref _atTicks, _clock.GetUtcNow().UtcTicks);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "face.queue.depth_failed");
                if (!_everRead) Volatile.Write(ref _depth, cap);
                Interlocked.Exchange(ref _atTicks, _clock.GetUtcNow().UtcTicks);
            }
            return Volatile.Read(ref _depth);
        }
        finally
        {
            _refresh.Release();
        }
    }

    private bool Fresh(TimeSpan ttl)
    {
        var at = Interlocked.Read(ref _atTicks);
        return at != 0 && _clock.GetUtcNow().UtcTicks - at < ttl.Ticks;
    }
}
