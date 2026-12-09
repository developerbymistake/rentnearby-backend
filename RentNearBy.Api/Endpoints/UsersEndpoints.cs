using RentNearBy.Api.Extensions;
using RentNearBy.Api.Filters;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Api.Endpoints;

public static class UsersEndpoints
{
    public static RouteGroupBuilder MapUsersEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/profile", UsersHandlers.GetProfile).RequireAuthorization();
        group.MapPut("/profile/name", UsersHandlers.UpdateName).RequireAuthorization();
        group.MapPut("/profile/contact-visibility", UsersHandlers.UpdateContactVisibility).RequireAuthorization();
        group.MapPut("/me/photo", UserPhotoHandlers.UploadPhoto).RequireAuthorization().DisableAntiforgery().LegacyPhotoGuarded(SocialErrorTypes.UseBatchPhotos).UserPhotoLimited().PhotoBodyLimited();
        group.MapDelete("/me/photo", UserPhotoHandlers.RemovePhoto).RequireAuthorization().LegacyPhotoGuarded(SocialErrorTypes.PhotosMinimum).UserPhotoLimited();
        group.MapGet("/me/photos", UserPhotoHandlers.GetMyPhotos).SeekerOnly();
        group.MapPut("/me/photos", UserPhotoHandlers.PutMyPhotos).SeekerOnly().DisableAntiforgery().UserPhotoLimited().PhotosBatchBodyLimited();
        group.MapGet("/reports", UsersHandlers.GetMyReports).RequireAuthorization();
        group.MapPut("/me/role-choice", RoleHandlers.ChooseRole).RequireAuthorization();
        group.MapPut("/me/role-correction", RoleHandlers.CorrectRole).RequireAuthorization();
        group.MapPost("/me/role-request", RoleHandlers.CreateRoleRequest).RequireAuthorization();
        group.MapGet("/me/role-request", RoleHandlers.GetMyRoleRequest).RequireAuthorization();

        return group;
    }
}
