using RentNearBy.Api.Handlers;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Infrastructure.Services.FaceAdmin;

namespace RentNearBy.Api.Extensions;

public static class FaceAdminApiExtensions
{
    // The API process only: the audit writer needs a request. Needs AddFaceStore and AddFaceWorker (called before it).
    public static IServiceCollection AddFaceAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<IFaceAdminAudit, HttpFaceAdminAudit>();
        return services.AddFaceAdminServices(configuration);
    }
}
