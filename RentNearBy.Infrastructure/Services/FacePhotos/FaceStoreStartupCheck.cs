using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// On by default; the admin switch decides. Without usable face keys the face check stays unavailable and the server still boots.
public sealed class FaceStoreStartupCheck(IConfiguration configuration, ILogger<FaceStoreStartupCheck>? logger = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (FaceStoreConfig.WantsFace(configuration) && !FaceStoreConfig.FaceEnabled(configuration))
            logger?.LogWarning("Face check unavailable: set a separate face Cloudinary account ({Missing})",
                string.Join(", ", FaceStoreConfig.MissingKeys(configuration)));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
