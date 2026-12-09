using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// Face:Enabled with missing face keys (or keys of the main account) stops the process at startup, like the main Cloudinary keys.
// With the face check off nothing is required, so a deploy before the keys are set still boots.
public sealed class FaceStoreStartupCheck(IConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (FaceStoreConfig.FaceEnabled(configuration)) FaceStoreConfig.Validate(configuration);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
