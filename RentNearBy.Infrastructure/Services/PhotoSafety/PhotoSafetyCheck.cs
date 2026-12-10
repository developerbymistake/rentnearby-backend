using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace RentNearBy.Infrastructure.Services.PhotoSafety;

public interface IPhotoSafetyCheck
{
    // Returns when the photo may be used (or the check is off). Throws PhotoRejectedException or
    // PhotoCheckUnavailableException. The stream is left at its start.
    Task EnsureAllowedAsync(Stream processedJpeg);
    // "off", "ready" or "not_ready" (GET /health).
    string State();
}

// One per process. Its own gate (never the image decode gate) bounds memory and CPU; the model loads once and a failed load is
// tried again after a pause.
public sealed class PhotoSafetyCheck : IPhotoSafetyCheck, IDisposable
{
    public static readonly TimeSpan LoadRetryAfter = TimeSpan.FromSeconds(60);

    private readonly PhotoSafetyOptions _options;
    private readonly Func<IPhotoSafetyModel> _load;
    private readonly ILogger<PhotoSafetyCheck>? _logger;
    private readonly TimeProvider _clock;
    private readonly IPhotoSafetyStore? _store;
    private readonly SemaphoreSlim _gate;
    private readonly TimeSpan _timeout;
    private readonly object _loadLock = new();
    private volatile IPhotoSafetyModel? _model;
    private DateTimeOffset _loadRetryAt;

    public PhotoSafetyCheck(PhotoSafetyOptions options, ILogger<PhotoSafetyCheck>? logger = null, Func<IPhotoSafetyModel>? load = null,
        TimeProvider? clock = null, TimeSpan? timeout = null, IPhotoSafetyStore? store = null)
    {
        _store = store;
        _options = options;
        _logger = logger;
        _load = load ?? (() => OnnxPhotoSafetyModel.Load(options.ModelDir, options.OnnxThreads));
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? TimeSpan.FromSeconds(options.TimeoutSeconds);
        _gate = new SemaphoreSlim(options.Concurrency, options.Concurrency);
    }

    // The admin switch has an effect only with a model folder.
    public bool ModelConfigured => !string.IsNullOrWhiteSpace(_options.ModelDir);

    internal int FreeSlots => _gate.CurrentCount;

    public string State() => !ModelConfigured ? "off" : _model is not null ? "ready" : "not_ready";

    public IPhotoSafetyModel? TryLoad()
    {
        if (_model is { } ready) return ready;
        if (!ModelConfigured) return null;
        lock (_loadLock)
        {
            if (_model is not null || _clock.GetUtcNow() < _loadRetryAt) return _model;
            try
            {
                _model = _load();
                _logger?.LogInformation("photo.safety.loaded {Model} {Version}", _model.Manifest.Name, _model.Manifest.Version);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _loadRetryAt = _clock.GetUtcNow() + LoadRetryAfter;
                _logger?.LogError(ex, "photo.safety.load_failed");
            }
            return _model;
        }
    }

    public async Task EnsureAllowedAsync(Stream processedJpeg)
    {
        if (!ModelConfigured) return;
        var setting = _store is null ? PhotoSafetyState.Default : await _store.GetAsync();
        if (!setting.Enabled) return;
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(_options.QueueWaitSeconds)))
        {
            _logger?.LogWarning("photo.safety.queue_full");
            throw new PhotoCheckUnavailableException("No free photo safety slot.");
        }

        var started = Stopwatch.GetTimestamp();
        var cancel = new CancellationTokenSource(_timeout);
        var start = processedJpeg.Position;
        // The slot is given back by the work itself: a timed out request never lets a second run start beside a running one.
        var work = Task.Run(() =>
        {
            try
            {
                var model = TryLoad() ?? throw new PhotoCheckUnavailableException("The photo safety model is not loaded.");
                var input = PhotoSafetyInput.From(processedJpeg, model.Manifest);
                processedJpeg.Position = start;
                return Score(model.Logits(input, cancel.Token));
            }
            finally
            {
                _gate.Release();
                cancel.Dispose();
            }
        });

        double score;
        try
        {
            score = await work.WaitAsync(_timeout);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A late failure of an abandoned run is observed here, so it never surfaces as an unobserved task exception.
            _ = work.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _logger?.LogError(ex, "photo.safety.failed {Milliseconds}", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw ex as PhotoCheckUnavailableException ?? new PhotoCheckUnavailableException("The photo safety check did not finish.", ex);
        }

        var rejected = score >= setting.Threshold;
        _logger?.LogInformation("photo.safety.checked {Score:F3} {Rejected} {Milliseconds}", score, rejected,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        if (_store != null) await _store.CountAsync(rejected);
        if (rejected) throw new PhotoRejectedException();
    }

    public static double[] Probabilities(float[] logits)
    {
        var max = logits.Max();
        var e = logits.Select(v => Math.Exp(v - max)).ToArray();
        var sum = e.Sum();
        return e.Select(v => v / sum).ToArray();
    }

    // P(medium) + P(high). A model that answers NaN has not checked anything.
    public static double Score(float[] logits)
    {
        var p = Probabilities(logits);
        var score = p[2] + p[3];
        return double.IsFinite(score) ? score : throw new PhotoCheckUnavailableException("The model gave no usable answer.");
    }

    public void Dispose() => _model?.Dispose();
}
