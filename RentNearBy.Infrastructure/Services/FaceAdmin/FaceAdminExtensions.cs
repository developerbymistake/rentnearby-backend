using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public static class FaceAdminExtensions
{
    // The review service and the triggers (api and both processes; IFaceAdminAudit is the API's). Needs AddFaceStore and AddFaceWorker (settler) too.
    public static IServiceCollection AddFaceAdminServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceAdminOptions>().Bind(configuration.GetSection(FaceAdminOptions.Section));
        services.AddSingleton<IFaceEmbeddingModelResolver, FaceEmbeddingModelResolver>();
        services.AddScoped<FaceReviewService>();
        services.AddScoped<IFaceReviewService>(sp => sp.GetRequiredService<FaceReviewService>());
        services.AddScoped<IFaceReverify, FaceReverifyService>();
        return services.AddFaceReembed(configuration);
    }

    // The re-embed job: hosted only in a worker or both process (raw Face:Role, like AddFaceWorker). The worker host calls this alone.
    public static IServiceCollection AddFaceReembed(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FaceAdminOptions>().Bind(configuration.GetSection(FaceAdminOptions.Section));
        if (FaceRoles.RunsWorker(configuration["Face:Role"] ?? FaceRoles.Api))
        {
            services.AddHostedService<FaceReembedService>();
            services.AddHostedService<FacePhotoRecheckService>();
        }
        return services;
    }
}
