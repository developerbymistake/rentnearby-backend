using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Api.Extensions;

// Face pictures (separate Cloudinary account): the store, its deletion queue, the clean-up and purge jobs, the account-deletion step.
// The store is built on first use, so a process without the face keys still boots (FaceStoreStartupCheck stops it when Face:Enabled).
public static class FaceStoreExtensions
{
    public static IServiceCollection AddFaceStore(this IServiceCollection services)
    {
        services.AddSingleton<IFacePhotoStore>(sp => new FacePhotoStore(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp => new Lazy<IFacePhotoStore>(() => sp.GetRequiredService<IFacePhotoStore>()));
        services.AddScoped<FaceDeletionQueue>();
        services.AddScoped<IAccountDeletionParticipant, FaceDeletionParticipant>();
        services.AddHostedService<FaceStoreStartupCheck>();
        services.AddHostedService<FaceCleanupService>();
        services.AddHostedService<FaceCheckPurgeService>();
        return services;
    }
}
