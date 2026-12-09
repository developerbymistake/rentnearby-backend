using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public static class FaceWorkerExtensions
{
    // The worker's services. The claim loop and the stats line are hosted only in a worker or both process (raw Face:Role, like FaceStoreConfig). The sweeper
    // needs no model, so the api process hosts it too: a dead or crash-looping worker must not hold users in Checking (its statements are safe to run from several processes).
    public static IServiceCollection AddFaceWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceWorkerOptions>().Bind(configuration.GetSection(FaceWorkerOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FaceWorkerOptions>, FaceWorkerOptionsValidation>();
        services.AddSingleton<FaceWorkerMetrics>();
        services.AddSingleton<IFaceWorkStore, FaceWorkStore>();
        services.AddSingleton<IFaceCheckSettler, FaceCheckSettler>();
        services.AddSingleton<FaceCheckProcessor>();
        services.AddSingleton<IFaceCheckProcessor>(sp => sp.GetRequiredService<FaceCheckProcessor>());
        if (string.Equals(configuration[$"{FaceWorkerOptions.Section}:Runner"], FaceWorkerOptions.RunnerFake, StringComparison.OrdinalIgnoreCase))
            services.AddSingleton<IFaceStageRunner, FakeFaceStageRunner>();
        var role = configuration["Face:Role"] ?? FaceRoles.Api;
        if (FaceRoles.RunsWorker(role)) services.AddHostedService<FaceWorkerService>();
        if (FaceRoles.RunsWorker(role) || FaceRoles.RunsApi(role)) services.AddHostedService<FaceStaleSweeper>();
        if (FaceRoles.RunsWorker(role)) services.AddHostedService<FaceWorkerStatsService>();
        return services;
    }
}

public sealed class FaceWorkerOptionsValidation(IHostEnvironment environment) : IValidateOptions<FaceWorkerOptions>
{
    public ValidateOptionsResult Validate(string? name, FaceWorkerOptions options)
    {
        var problems = FaceWorkerOptionsRules.Problems(options, environment.EnvironmentName);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
