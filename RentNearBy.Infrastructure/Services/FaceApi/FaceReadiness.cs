using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceModels;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Infrastructure.Services.FaceApi;

// Can a photo check really run here? While it cannot, the gate blocks nobody, no new check is accepted and the worker claims nothing.
public sealed class FaceReadiness(IOptions<FaceOptions> face, IConfiguration configuration, IServiceProvider services) : IFaceReadiness
{
    public const string Disabled = "disabled";
    public const string Integrity = "integrity";
    public const string Models = "models";

    private readonly bool _integrityConfigured = PlayIntegrityOptions.From(configuration).IsConfigured;
    private readonly bool _fakeRunner = string.Equals(configuration[$"{FaceWorkerOptions.Section}:Runner"], FaceWorkerOptions.RunnerFake, StringComparison.OrdinalIgnoreCase);

    public string? Missing()
    {
        var o = face.Value;
        if (!o.Enabled) return Disabled;
        if (_fakeRunner) return null;
        if (!o.LoadTestBypassIntegrity && !_integrityConfigured) return Integrity;
        // The models belong to the worker; an api-only process cannot see them.
        if (FaceRoles.RunsWorker(o.Role) && services.GetService<FaceModelState>() is { } state && state.TryGet() is null) return Models;
        return null;
    }
}
