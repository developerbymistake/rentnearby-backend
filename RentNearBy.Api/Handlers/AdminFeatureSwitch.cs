using System.Security.Claims;
using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminFeatureSwitch
{
    public static async Task<IResult> GetAsync(IUnitOfWork unitOfWork, string key, string notFoundMessage)
    {
        var flag = await unitOfWork.AppFeatureFlags.GetByKeyAsync(key);
        return flag == null ? NotFoundResponse(notFoundMessage) : OkResponse(ToDto(flag));
    }

    // beforeSave runs after the flag fields are set and before SaveChanges (audit row); onChanged runs after the save (cache invalidate).
    public static async Task<IResult> UpdateAsync(
        UpdateTripExecutionRequest request, IValidator<UpdateTripExecutionRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ILoggerFactory loggerFactory, string key, string notFoundMessage, string logCategory,
        Action onChanged, Func<AppFeatureFlag, Task>? beforeSave = null)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var flag = await unitOfWork.AppFeatureFlags.GetByKeyAsync(key);
        if (flag == null) return NotFoundResponse(notFoundMessage);

        flag.IsEnabled = request.IsEnabled!.Value;
        flag.Reason = request.Reason;
        var adminIdClaim = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        flag.UpdatedByAdminId = Guid.TryParse(adminIdClaim, out var adminId) ? adminId : null;
        flag.UpdatedAt = DateTime.UtcNow;

        if (beforeSave != null) await beforeSave(flag);
        await unitOfWork.AppFeatureFlags.UpdateAsync(flag);
        await unitOfWork.SaveChangesAsync();

        onChanged();
        loggerFactory.CreateLogger(logCategory)
            .LogInformation("{Key} switched to {Enabled} by admin {AdminId}", key, flag.IsEnabled, flag.UpdatedByAdminId);

        return OkResponse(ToDto(flag));
    }

    private static object ToDto(AppFeatureFlag flag) => new
    {
        isEnabled = flag.IsEnabled,
        updatedByAdminId = flag.UpdatedByAdminId,
        updatedAt = flag.UpdatedAt,
        reason = flag.Reason,
    };
}
