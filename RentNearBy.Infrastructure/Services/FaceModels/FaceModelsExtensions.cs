using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Infrastructure.Services.FaceModels;

public static class FaceModelsExtensions
{
    // Worker lane wires this. Nothing loads until a model is used: an api process loads no model, and building a consumer never throws.
    public static IServiceCollection AddFaceModels(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceModelOptions>().Bind(configuration.GetSection(FaceModelOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FaceModelOptions>, FaceModelOptionsValidation>();
        services.AddSingleton(sp => new FaceModelState(() =>
        {
            var o = sp.GetRequiredService<IOptions<FaceModelOptions>>().Value;
            var stage = sp.GetService<FaceStageOptions>() ?? FaceStageOptionsBinder.From(configuration);
            if (o.UseFake) return new FakeFaceModels(o.FakeLatencyMilliseconds, o.FakeFailureRate, o.FakeLiveScore).AsSet(stage);
            var threads = sp.GetRequiredService<IOptions<FaceOptions>>().Value.OnnxThreads;
            return FaceModelLoader.Load(o.ResolvedDir(), threads, o, stage);
        }, sp.GetService<ILogger<FaceModelState>>()));
        services.AddSingleton<IFaceModelSet>(sp => new StateFaceModels(sp.GetRequiredService<FaceModelState>()));
        services.AddHostedService<FaceModelStartupLoad>();
        return services;
    }
}

// A missing or altered file never stops the host: it is logged, the check is "not ready", and the load is tried again after a pause.
public sealed class FaceModelState(Func<IFaceModelSet> load, ILogger<FaceModelState>? logger = null, TimeProvider? clock = null) : IDisposable
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private volatile IFaceModelSet? _set;
    private DateTimeOffset _retryAt;

    public IFaceModelSet? TryGet()
    {
        if (_set is { } ready) return ready;
        lock (_gate)
        {
            if (_set is not null || _clock.GetUtcNow() < _retryAt) return _set;
            try
            {
                _set = load();
                logger?.LogInformation("face.models.loaded {Embedder} {MatchThreshold} {DuplicateThreshold}", _set.EmbeddingModel, _set.MatchThreshold, _set.DuplicateThreshold);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _retryAt = _clock.GetUtcNow() + RetryAfter;
                // FaceModelException text names the model entry only, never a path.
                logger?.LogError("face.models.failed {Error} {Detail}", ex.GetType().Name, ex is FaceModelException ? ex.Message : string.Empty);
            }
            return _set;
        }
    }

    public IFaceModelSet Get() => TryGet() ?? throw new FaceModelException("The face models are not loaded.");

    public void Dispose() => (_set as IDisposable)?.Dispose();
}

internal sealed class StateFaceModels(FaceModelState state) : IFaceModelSet
{
    public IFaceDetector Detector => state.Get().Detector;
    public ISpoofClassifier Spoof => state.Get().Spoof;
    public IFaceEmbedder Embedder => state.Get().Embedder;
    public string ModelVersion => state.Get().ModelVersion;
    public string EmbeddingModel => state.Get().EmbeddingModel;
    public float MatchThreshold => state.Get().MatchThreshold;
    public float DuplicateThreshold => state.Get().DuplicateThreshold;
    public IReadOnlyList<FaceModelInfo> Models => state.Get().Models;
}

// A worker process loads (and checks the hashes of) its models at startup, and says in the log what keeps the photo check from running.
public sealed class FaceModelStartupLoad(IOptions<FaceOptions> face, IServiceProvider services, ILogger<FaceModelStartupLoad> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var o = face.Value;
        if (!o.Enabled) return Task.CompletedTask;
        if (FaceRoles.RunsWorker(o.Role)) services.GetRequiredService<FaceModelState>().TryGet();
        if (services.GetService<IFaceReadiness>()?.Missing() is { } missing) logger.LogError("face.not_ready {Missing}", missing);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
