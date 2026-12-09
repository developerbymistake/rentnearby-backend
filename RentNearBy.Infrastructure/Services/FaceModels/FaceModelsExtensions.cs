using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceModels;

public static class FaceModelsExtensions
{
    // Worker lane wires this. IFaceModelSet is a lazy singleton: an api process that never resolves it loads no model.
    public static IServiceCollection AddFaceModels(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceModelOptions>().Bind(configuration.GetSection(FaceModelOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FaceModelOptions>, FaceModelOptionsValidation>();
        services.AddSingleton<IFaceModelSet>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<FaceModelOptions>>().Value;
            if (o.UseFake) return new FakeFaceModels(o.FakeLatencyMilliseconds, o.FakeFailureRate, o.FakeLiveScore).AsSet();
            var threads = sp.GetRequiredService<IOptions<FaceOptions>>().Value.OnnxThreads;
            return FaceModelLoader.Load(o.ResolvedDir(), threads, o);
        });
        services.AddHostedService<FaceModelStartupLoad>();
        return services;
    }
}

// A worker process loads (and checks the hashes of) its models at startup, so a missing or altered file stops the worker before it claims a row.
public sealed class FaceModelStartupLoad(IOptions<FaceOptions> face, IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var o = face.Value;
        if (o.Enabled && FaceRoles.RunsWorker(o.Role)) _ = services.GetRequiredService<IFaceModelSet>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
