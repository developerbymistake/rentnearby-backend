using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RentNearBy.Infrastructure.Services.PhotoSafety;

public static class PhotoSafetyExtensions
{
    // For the process that serves uploads. A bad number stops the start; a missing or altered model does not.
    public static IServiceCollection AddPhotoSafety(this IServiceCollection services, IConfiguration configuration)
    {
        var options = PhotoSafetyOptions.From(configuration);
        services.AddMemoryCache();
        services.AddSingleton<IPhotoSafetyStore>(sp => new PhotoSafetyStore(sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<PhotoSafetyStore>>()));
        services.AddSingleton(sp => new PhotoSafetyCheck(options, sp.GetService<ILogger<PhotoSafetyCheck>>(),
            store: sp.GetRequiredService<IPhotoSafetyStore>()));
        services.AddSingleton<IPhotoSafetyCheck>(sp => sp.GetRequiredService<PhotoSafetyCheck>());
        services.AddHostedService<PhotoSafetyStartupLoad>();
        return services;
    }
}

// Loads the model beside the start, so the first upload does not pay for it and a broken folder shows in the log at once.
public sealed class PhotoSafetyStartupLoad(PhotoSafetyCheck check) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (check.ModelConfigured) _ = Task.Run(check.TryLoad, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
