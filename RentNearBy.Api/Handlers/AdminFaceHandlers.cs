using System.Security.Claims;
using FluentValidation;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Api.Handlers;

// The two photo-check switches (AppFeatureKeys.FaceVerifyEnabled seeded on, FaceGate seeded off). Body in AdminFeatureSwitch.
public static class AdminFaceHandlers
{
    private const string NotFound = "Setting not found";

    public static Task<IResult> GetVerify(IUnitOfWork unitOfWork)
        => AdminFeatureSwitch.GetAsync(unitOfWork, AppFeatureKeys.FaceVerifyEnabled, NotFound);

    public static Task<IResult> GetGate(IUnitOfWork unitOfWork)
        => AdminFeatureSwitch.GetAsync(unitOfWork, AppFeatureKeys.FaceGate, NotFound);

    public static Task<IResult> UpdateVerify(
        UpdateTripExecutionRequest request, IValidator<UpdateTripExecutionRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, IFaceFlags flags, ILoggerFactory loggerFactory, HttpContext http, ApplicationDbContext db)
        => Update(request, validator, principal, unitOfWork, flags, loggerFactory, http, db, AppFeatureKeys.FaceVerifyEnabled);

    public static Task<IResult> UpdateGate(
        UpdateTripExecutionRequest request, IValidator<UpdateTripExecutionRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, IFaceFlags flags, ILoggerFactory loggerFactory, HttpContext http, ApplicationDbContext db)
        => Update(request, validator, principal, unitOfWork, flags, loggerFactory, http, db, AppFeatureKeys.FaceGate);

    private static Task<IResult> Update(
        UpdateTripExecutionRequest request, IValidator<UpdateTripExecutionRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, IFaceFlags flags, ILoggerFactory loggerFactory, HttpContext http, ApplicationDbContext db, string key)
        => AdminFeatureSwitch.UpdateAsync(request, validator, principal, unitOfWork, loggerFactory, key, NotFound, "FaceSwitch",
            flags.Invalidate,
            flag => AdminActionLog.AuditAsync(http, db, AdminAuditActions.FaceSwitch, AdminAuditActions.TargetFeatureFlag, null,
                $"{key}={(flag.IsEnabled ? "on" : "off")}", http.RequestAborted));
}
