using RentNearBy.Infrastructure.Services.FacePhotos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public static class FaceStagesExtensions
{
    public static IServiceCollection AddFaceStages(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceStageOptions>().Bind(configuration.GetSection(FaceStageOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FaceStageOptions>, FaceStageOptionsValidation>();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FaceStageOptions>>().Value);
        services.AddOptions<FaceOptions>().Bind(configuration.GetSection(FaceOptions.Section))
            .PostConfigure(o => o.Enabled = FaceStoreConfig.FaceEnabled(configuration));
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<FaceOptions>>().Value);

        // The integrity fake exists only for a staging load test: bypass flag on AND not Production. Otherwise the real Google decode.
        services.AddSingleton<IFaceIntegrityVerifier>(sp =>
        {
            var face = sp.GetRequiredService<IOptions<FaceOptions>>().Value;
            if (face.LoadTestBypassIntegrity)
            {
                if (IsProduction(sp)) throw new InvalidOperationException("Face:LoadTestBypassIntegrity must be off in Production.");
                return new BypassFaceIntegrityVerifier();
            }
            var integrity = PlayIntegrityOptions.From(configuration);
            if (face.Enabled && !integrity.IsConfigured)
                sp.GetRequiredService<ILogger<PlayIntegrityClient>>().LogError("face.integrity.not_configured: PlayIntegrity package, service account and certificate digests are required, every check will end as Error");
            return new PlayIntegrityClient(integrity, face.RequiredIntegrity, sp.GetRequiredService<ILogger<PlayIntegrityClient>>());
        });
        services.AddSingleton<IFaceImageDecoder, FaceImageDecoder>();
        services.AddSingleton<IFaceEmbeddingIndex, FaceEmbeddingIndexService>();
        services.AddSingleton<IFaceProfilePhotos>(sp => new FaceProfilePhotos(sp.GetRequiredService<IServiceScopeFactory>(), FaceProfilePhotos.NewClient(), sp.GetRequiredService<ILogger<FaceProfilePhotos>>()));
        // Only a process that serves the API has FCM and the push services; the worker host does not (raw Face:Role, like FaceWorkerExtensions).
        if (FaceRoles.RunsApi(configuration["Face:Role"] ?? FaceRoles.Api)) services.AddHostedService<FaceReviewAdminPush>();
        services.AddSingleton<IFaceSettledListener, FaceStageListener>();
        services.TryAddSingleton<IFaceStageRunner, FaceStageRunner>();
        return services;
    }

    private static bool IsProduction(IServiceProvider sp)
    {
        var env = sp.GetRequiredService<IHostEnvironment>().EnvironmentName;
        return string.IsNullOrWhiteSpace(env) || string.Equals(env, "Production", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class FaceStageOptionsValidation : IValidateOptions<FaceStageOptions>
{
    public ValidateOptionsResult Validate(string? name, FaceStageOptions options)
    {
        var problems = FaceStageRules.Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}

public static class FaceStageOptionsBinder
{
    public static FaceStageOptions From(IConfiguration configuration)
    {
        var options = new FaceStageOptions();
        configuration.GetSection(FaceStageOptions.Section).Bind(options);
        return options;
    }
}
