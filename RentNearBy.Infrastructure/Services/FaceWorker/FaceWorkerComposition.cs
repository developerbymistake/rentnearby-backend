using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Infrastructure.Services.FaceModels;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

// What a worker process and the face-bench harness both need besides the worker itself: the models and the stage runner.
// The stage lane adds its IFaceStageRunner registration HERE (one place), so the worker host and the benchmark always run the same pipeline.
public static class FaceWorkerComposition
{
    public static IServiceCollection AddStageServices(this IServiceCollection services, IConfiguration configuration)
        => services.AddFaceModels(configuration).AddFaceStages(configuration);
}
