using System.Security.Claims;
using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// New trip map switch (AppFeatureKeys.MapDiscoveryEnabled row, seeded on). Body in AdminFeatureSwitch.
public static class AdminMapDiscoveryHandlers
{
    private const string NotFound = "Map discovery setting not found";

    public static Task<IResult> Get(IUnitOfWork unitOfWork)
        => AdminFeatureSwitch.GetAsync(unitOfWork, AppFeatureKeys.MapDiscoveryEnabled, NotFound);

    public static Task<IResult> Update(
        UpdateTripExecutionRequest request, IValidator<UpdateTripExecutionRequest> validator,
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, IMapDiscoveryFeatureReader reader, ILoggerFactory loggerFactory)
        => AdminFeatureSwitch.UpdateAsync(request, validator, principal, unitOfWork, loggerFactory,
            AppFeatureKeys.MapDiscoveryEnabled, NotFound, "MapDiscoverySwitch", reader.Invalidate);
}
