using RentNearBy.Infrastructure.Services.FacePhotos;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Endpoints;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceApi;
using StackExchange.Redis;

namespace RentNearBy.Api.Extensions;

// The /api/v1/face routes and their services (the picture store is AddFaceStore). Routes are mapped only in an api or both process.
public static class FaceFeatureExtensions
{
    public static IServiceCollection AddFaceFeature(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceOptions>().Bind(configuration.GetSection(FaceOptions.Section))
            .PostConfigure(o => o.Enabled = FaceStoreConfig.FaceEnabled(configuration)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FaceOptions>, FaceOptionsValidation>();
        services.AddSingleton<IFaceReadiness, FaceReadiness>();
        services.AddSingleton<IFaceFlags, FaceFlagReader>();
        services.AddSingleton<IFaceQueueDepth, FaceQueueDepth>();
        services.AddSingleton<IFaceSessionStore>(sp => sp.GetService<IConnectionMultiplexer>() is null
            ? new MemoryFaceSessionStore()
            : new RedisFaceSessionStore(sp.GetRequiredService<RedisGuarded>()));
        services.AddScoped<IFaceCheckStore, FaceCheckStore>();
        services.AddScoped<IFaceFrameDiscard, FaceFrameDiscard>();
        services.AddScoped<FaceService>();
        return services;
    }

    public static IEndpointRouteBuilder MapFaceFeature(this IEndpointRouteBuilder app)
    {
        if (!FaceRoles.RunsApi(app.ServiceProvider.GetRequiredService<IOptions<FaceOptions>>().Value.Role)) return app;
        app.MapGroup("/api/v1/face").WithTags("Face").MapFaceEndpoints();
        return app;
    }
}

// Startup refusals (FaceOptionsRules): a staging-only bypass in Production, a bad role, a bad range. The host reports Production when the environment is unset.
public sealed class FaceOptionsValidation(IHostEnvironment environment) : IValidateOptions<FaceOptions>
{
    public ValidateOptionsResult Validate(string? name, FaceOptions options)
    {
        var problems = FaceOptionsRules.Problems(options, environment.EnvironmentName);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
