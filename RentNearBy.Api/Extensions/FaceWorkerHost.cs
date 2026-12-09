using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceAdmin;
using RentNearBy.Infrastructure.Services.FaceWorker;
using StackExchange.Redis;

namespace RentNearBy.Api.Extensions;

public static class FaceWorkerHost
{
    private static HostApplicationBuilder NewBuilder(string[] args) => Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
        EnvironmentName = EnvironmentName(),
    });

    public static string EnvironmentName()
        => Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } web ? web
            : Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") is { Length: > 0 } host ? host : Environments.Production;

    public static bool IsWorkerRole(string[] args)
        => string.Equals(NewBuilder(args).Configuration["Face:Role"], FaceRoles.Worker, StringComparison.OrdinalIgnoreCase);

    public static async Task RunAsync(string[] args)
    {
        var builder = NewBuilder(args);
        var problems = Problems(builder.Configuration, builder.Environment.EnvironmentName);
        if (problems.Count > 0) throw new InvalidOperationException(string.Join(" ", problems));
        Configure(builder.Services, builder.Configuration);
        await builder.Build().RunAsync();
    }

    public static IReadOnlyList<string> Problems(Microsoft.Extensions.Configuration.IConfiguration configuration, string? environmentName)
    {
        var problems = new List<string>();
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(configuration["REDIS_URL"]))
            problems.Add("REDIS_URL is required for the face worker.");
        return problems;
    }

    public static void Configure(IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var connection = JobDb.ConnectionStringFor(DbLockConnectionString.Resolve(configuration));
        services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(connection, n => n.UseNetTopologySuite()));
        services.AddMemoryCache();
        services.AddSingleton<EdgeMetrics>();
        services.AddSingleton<RedisGuarded>();
        var redisUrl = configuration["REDIS_URL"];
        if (!string.IsNullOrWhiteSpace(redisUrl)) services.AddSingleton<IConnectionMultiplexer>(_ => ServiceCollectionExtensions.ConnectRedis(redisUrl));
        services.AddFaceStore();
        services.AddFaceFeature(configuration);
        services.AddFaceWorker(configuration);
        services.AddStageServices(configuration);
        services.AddFaceReembed(configuration);
    }
}
