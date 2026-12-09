using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Photos;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Admin removes a user's profile picture: columns cleared (UpdatedAt set = "removed by the admin"), notice in the same
// transaction, the file after the commit. The app asks the user for a new picture.
public static class AdminUserPhotoHandlers
{
    public const string ClearProfilePhotoSql = """
        WITH old AS (SELECT "Id", "ProfilePhotoPath" FROM "Users" WHERE "Id" = @id AND "ProfilePhotoPath" IS NOT NULL FOR UPDATE)
        UPDATE "Users" u SET "ProfilePhotoUrl" = NULL, "ProfilePhotoPath" = NULL, "ProfilePhotoUpdatedAt" = now(), "UpdatedAt" = now()
        FROM old WHERE u."Id" = old."Id"
        RETURNING old."ProfilePhotoPath" AS "OldPath"
        """;

    public const string RemovedTitle = "Your profile photo was removed";
    public const string RemovedBody = "Please add a new one.";

    private sealed class ProfilePhotoClearRow
    {
        public string? OldPath { get; set; }
    }

    // The user row is locked first, then the photo list read under that lock decides legacy or per-photo: a first batch upload cannot slip in between.
    public static async Task<IResult> RemoveProfilePhoto(
        Guid id, Guid? photoId, HttpContext http, IUnitOfWork unitOfWork, ApplicationDbContext db, IPhotoService photoService, IServiceProvider sp,
        IHubContext<NotificationHub> hubContext, UserPhotosService photos, CloudinaryDeletionQueue deletions)
    {
        ProfilePhotoClearRow? cleared = null;
        UserPhotosApply? applied = null;
        NotificationEvent? notification = null;
        IReadOnlyList<DeletionRow> legacy = [];
        var notFound = "No profile photo";
        await unitOfWork.BeginTransactionAsync();
        try
        {
            var state = await photos.LockAsync(id);
            if (state is null) notFound = "User not found";
            else if (state.Rows.Count > 0 && await db.Users.AsNoTracking().AnyAsync(u => u.Id == id && u.RoleId == UserRoles.SeekerId))
            {
                if (photoId is null)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    return SocialHttp.Error(SocialErrorTypes.PhotoPlanInvalid);
                }
                var final = UserPhotoPlan.AfterRemove(state.Rows, photoId.Value);
                if (final is null) notFound = "Photo not found";
                else
                {
                    applied = await photos.ApplyAsync(id, state, final);
                    if (final.Count < SocialLimits.PhotosMin) notification = BuildNotice(id);
                }
            }
            else
            {
                if (state.Rows.Count > 0) legacy = await photos.ClearRowsAsync(id, state.MirrorPath);
                cleared = (await db.Database.SqlQueryRaw<ProfilePhotoClearRow>(ClearProfilePhotoSql,
                        new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id })
                    .ToListAsync()).FirstOrDefault();
                if (cleared != null || legacy.Count > 0) notification = BuildNotice(id);
            }
            if (cleared == null && applied == null && legacy.Count == 0)
            {
                await unitOfWork.RollbackTransactionAsync();
                return NotFoundResponse(notFound);
            }
            if (notification != null)
            {
                InboxPush.Stage(db, notification, DateTime.UtcNow);
                await unitOfWork.SaveChangesAsync();
            }
            await unitOfWork.CommitTransactionAsync();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        if (applied != null) await deletions.RunNowAsync(applied.Deletions);
        else
        {
            await deletions.RunNowAsync(legacy);
            if (cleared != null) await PhotoCleanup.TryDeleteAsync(photoService, cleared.OldPath, PhotoCleanup.Logger(sp));
        }
        if (notification != null) await AdminHandlers.SendGoLiveNotificationAsync(hubContext, notification);
        AdminActionLog.Write(http, "user.profile_photo.remove", id);
        return NoContentResponse();
    }

    public static NotificationEvent BuildNotice(Guid userId) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = userId,
        Type = NotificationTypes.ProfilePhotoRemoved,
        Title = RemovedTitle,
        Body = RemovedBody,
        ActionRoute = UserNotificationRoutes.ProfilePhoto,
        CreatedAt = DateTime.UtcNow,
    };
}
