using System.Security.Claims;
using FluentValidation;
using Mapster;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Api.Handlers.Paged;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class UsersHandlers
{
    public static async Task<IResult> GetProfile(ClaimsPrincipal principal, IUnitOfWork unitOfWork, IMemoryCache cache, IUsernameService usernames)
    {
        if (!TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var user = await unitOfWork.Users.GetByIdAsync(userId);
        if (user == null) return NotFoundResponse("User not found");

        return OkResponse(await BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    // Two independent identity/privacy actions, two independent endpoints — was previously one
    // combined UpdateProfile handler that always required Name even when only the visibility
    // toggle changed. Each is its own user-facing action in the app (edit-name sheet vs.
    // visibility-confirm sheet) with its own validation shape, so they get their own routes
    // rather than one generic endpoint doing partial updates via nullable fields.
    public static async Task<IResult> UpdateName(
        UpdateNameRequest request,
        ClaimsPrincipal principal,
        IValidator<UpdateNameRequest> validator,
        IUnitOfWork unitOfWork,
        IMemoryCache cache,
        IUsernameService usernames,
        INameChangeGate nameGate)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (!TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var user = await unitOfWork.Users.GetByIdAsync(userId);
        if (user == null) return NotFoundResponse("User not found");

        // Spec 23.9: an account with a traveller profile keeps the 14-day name rule on this route too.
        if (SocialRules.IsNameChange(user.Name, request.Name!.Trim()) && await nameGate.TryStampAsync(userId) is { } nextAllowedAt)
            return ErrorResponse(SocialErrorTypes.StatusOf(SocialErrorTypes.NameChangeTooSoon),
                SocialErrorTypes.MessageOf(SocialErrorTypes.NameChangeTooSoon), SocialErrorTypes.NameChangeTooSoon,
                new { nextAllowedAt, retryAfterSeconds = RateLimitRetry.Seconds(nextAllowedAt, DateTime.UtcNow) });

        user.Name = request.Name!;
        user.UpdatedAt = DateTime.UtcNow;

        await unitOfWork.Users.UpdateAsync(user);
        await unitOfWork.SaveChangesAsync();

        return OkResponse(await BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    public static async Task<IResult> UpdateContactVisibility(
        UpdateContactVisibilityRequest request,
        ClaimsPrincipal principal,
        IValidator<UpdateContactVisibilityRequest> validator,
        IUnitOfWork unitOfWork,
        IMemoryCache cache,
        IUsernameService usernames)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return BadRequestResponse(validation.Errors[0].ErrorMessage);

        if (!TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var user = await unitOfWork.Users.GetByIdAsync(userId);
        if (user == null) return NotFoundResponse("User not found");

        var visible = request.IsContactVisible!.Value;
        if (!visible && UserRoles.ListingKindOf(user.RoleId) != null)
            return ConflictResponse("Owners keep their contact number visible.", "ContactVisibilityLocked");

        user.IsContactVisible = visible;
        user.UpdatedAt = DateTime.UtcNow;

        await unitOfWork.Users.UpdateAsync(user);
        await unitOfWork.SaveChangesAsync();

        return OkResponse(await BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    public static async Task<IResult> GetMyReports(
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, IRateLimitService limiter, HttpContext http,
        string? cursor = null, int page = 1, int pageSize = ListPaging.PageSize)
    {
        if (!TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        return await ListPageHandlers.ReportsAsync(
            $"reports:mine:{userId}", userId, limiter, http, cursor, page, pageSize,
            (no, size) => unitOfWork.ListingReports.GetPagedForReporterAsync(userId, no, size),
            (at, last, take) => unitOfWork.ListingReports.GetForReporterAfterAsync(userId, at, last, take));
    }

    internal static async Task<UserDto> BuildUserDtoAsync(User user, IUnitOfWork unitOfWork, IMemoryCache cache, IUsernameService usernames)
    {
        await usernames.EnsureAsync(user);
        var dto = user.Adapt<UserDto>();
        var profileGender = await unitOfWork.Users.GetSocialGenderAsync(user.Id);
        dto.ProfileCompleted = profileGender != null;
        // Before the profile exists this is the gender chosen at account creation.
        dto.Gender = profileGender ?? user.Gender;
        // Owners have no profile photos; one indexed read (at most 3 rows) for a traveller.
        if (user.RoleId == UserRoles.SeekerId)
            dto.Photos = (await unitOfWork.Users.GetPhotoUrlsAsync(user.Id)).Select((url, i) => new ProfilePhotoDto { Position = i + 1, Url = url }).ToList();
        dto.RoleTabActive = TabState.IsActive(await ConfigHandlers.GetAppTabsCachedAsync(unitOfWork, cache), UserRoles.TabKeyOf(user.RoleId));
        var latest = await unitOfWork.RoleChangeRequests.GetLatestForUserAsync(user.Id);
        dto.RoleRequestStatus = latest?.Status;
        dto.RoleRequestReason = latest?.Status == RoleChangeRequestStatuses.Rejected ? latest.RejectionReason : null;
        dto.NextRoleRequestAt = RoleChangeRules.NextRequestAllowedAt(latest?.Status, latest?.ReviewedAt, DateTime.UtcNow);
        bool submittedHistory = false, everApproved = false;
        // FB-33: one projected statement per owner kind (was up to four).
        if (user.RoleId == UserRoles.StayOwnerId)
        {
            var facts = await unitOfWork.Stays.GetOwnerFactsAsync(user.Id);
            dto.StayStatus = facts.Status;
            submittedHistory = facts.SubmittedHistory;
            everApproved = facts.EverApproved;
            dto.RoleLocked = RoleChangeRules.IsLocked(ListingKinds.Stay, everApproved, dto.StayStatus);
            dto.ListingDeleted = dto.StayStatus == null && facts.HasDeleted;
        }
        if (user.RoleId == UserRoles.TaxiDriverId)
        {
            var facts = await unitOfWork.Taxis.GetOwnerFactsAsync(user.Id);
            dto.TaxiStatus = facts.Status;
            submittedHistory = facts.SubmittedHistory;
            everApproved = facts.EverApproved;
            dto.RoleLocked = RoleChangeRules.IsLocked(ListingKinds.Taxi, everApproved, dto.TaxiStatus);
            dto.ListingDeleted = dto.TaxiStatus == null && facts.HasDeleted;
        }
        dto.CanCorrectRole = user.RoleConfirmedAt != null && !user.RoleCorrectionUsed
            && (user.RoleId == UserRoles.StayOwnerId || user.RoleId == UserRoles.TaxiDriverId)
            && latest?.Status != RoleChangeRequestStatuses.Pending
            && !submittedHistory;
        return dto;
    }

    internal static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        userId = Guid.Empty;
        var value = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return value != null && Guid.TryParse(value, out userId);
    }
}
