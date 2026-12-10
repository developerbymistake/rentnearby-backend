using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Photos;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Photos;
using RentNearBy.Infrastructure.Services.PhotoSafety;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Profile picture (any role): replace (PUT) or remove (DELETE). The old file goes after the statement committed.
public static class UserPhotoHandlers
{
    public const string SetProfilePhotoSql = """
        WITH old AS (SELECT "Id", "ProfilePhotoPath" FROM "Users" WHERE "Id" = @user FOR UPDATE)
        UPDATE "Users" u SET "ProfilePhotoUrl" = @url, "ProfilePhotoPath" = @path, "ProfilePhotoUpdatedAt" = now(), "UpdatedAt" = now()
        FROM old WHERE u."Id" = old."Id"
        RETURNING old."ProfilePhotoPath" AS "OldPath"
        """;

    // The user's own Remove: columns cleared with ProfilePhotoUpdatedAt = NULL (a non-null value means "removed by the admin",
    // which asks for a new photo). A user without a photo is left untouched, so an admin removal keeps its ask.
    public const string RemoveOwnPhotoSql = """
        WITH old AS (SELECT "Id", "ProfilePhotoPath" FROM "Users" WHERE "Id" = @user AND "ProfilePhotoUrl" IS NOT NULL FOR UPDATE)
        UPDATE "Users" u SET "ProfilePhotoUrl" = NULL, "ProfilePhotoPath" = NULL, "ProfilePhotoUpdatedAt" = NULL, "UpdatedAt" = now()
        FROM old WHERE u."Id" = old."Id"
        RETURNING old."ProfilePhotoPath" AS "OldPath"
        """;

    private sealed class ProfilePhotoSwapRow
    {
        public string? OldPath { get; set; }
    }

    private static async Task<(List<ProfilePhotoSwapRow> Rows, bool Blocked, IReadOnlyList<DeletionRow> Cleared)> RunLockedAsync(
        ApplicationDbContext db, UserPhotosService photos, Guid userId, bool seeker, string sql, params NpgsqlParameter[] args)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var user = new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId };
        if ((await db.Database.SqlQueryRaw<string>(UserPhotosService.LockUserSql, user).ToListAsync()).Count == 0) return ([], false, []);
        var count = (await db.Database.SqlQueryRaw<int>(UserPhotosService.CountSql,
            new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId }).ToListAsync()).FirstOrDefault();
        if (seeker && (count > 0 || (await db.Database.SqlQueryRaw<bool>(UserPhotosService.ProfileExistsSql,
                new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId }).ToListAsync()).FirstOrDefault()))
            return ([], true, []);
        var rows = await db.Database.SqlQueryRaw<ProfilePhotoSwapRow>(sql,
            [new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId }, .. args]).ToListAsync();
        IReadOnlyList<DeletionRow> cleared = count > 0 ? await photos.ClearRowsAsync(userId, rows.FirstOrDefault()?.OldPath) : [];
        await tx.CommitAsync();
        return (rows, false, cleared);
    }

    public static async Task<IResult> UploadPhoto(
        IFormFile? photo, ClaimsPrincipal principal, ApplicationDbContext db, IUnitOfWork unitOfWork,
        IPhotoService photoService, IMemoryCache cache, IUsernameService usernames, IServiceProvider sp,
        UserPhotosService photos, CloudinaryDeletionQueue deletions)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        if (PhotoUpload.Check(photo) is { } bad) return bad;

        var logger = PhotoCleanup.Logger(sp);
        string url, filePath;
        using (var stream = photo!.OpenReadStream())
            (url, filePath) = await photoService.SaveProfilePhotoAsync(stream, photo.FileName, userId);

        List<ProfilePhotoSwapRow> rows;
        bool blocked;
        IReadOnlyList<DeletionRow> cleared;
        try
        {
            (rows, blocked, cleared) = await RunLockedAsync(db, photos, userId, SeekerGate.IsSeeker(principal), SetProfilePhotoSql,
                new NpgsqlParameter("url", NpgsqlDbType.Varchar) { Value = url },
                new NpgsqlParameter("path", NpgsqlDbType.Varchar) { Value = filePath });
        }
        catch
        {
            await PhotoCleanup.TryDeleteAsync(photoService, filePath, logger);
            throw;
        }
        if (rows.Count == 0)
        {
            await PhotoCleanup.TryDeleteAsync(photoService, filePath, logger);
            return blocked ? SocialHttp.Error(SocialErrorTypes.UseBatchPhotos) : NotFoundResponse("User not found");
        }

        await deletions.RunNowAsync(cleared);
        var oldPath = rows[0].OldPath;
        if (oldPath != filePath) await PhotoCleanup.TryDeleteAsync(photoService, oldPath, logger);

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null) return NotFoundResponse("User not found");
        return OkResponse(await UsersHandlers.BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    // DELETE /users/me/photo: idempotent, answers the UserDto like the PUT (no notice, no hub event).
    public static async Task<IResult> RemovePhoto(
        ClaimsPrincipal principal, ApplicationDbContext db, IUnitOfWork unitOfWork,
        IPhotoService photoService, IMemoryCache cache, IUsernameService usernames, IServiceProvider sp,
        UserPhotosService photos, CloudinaryDeletionQueue deletions)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var (rows, blocked, cleared) = await RunLockedAsync(db, photos, userId, SeekerGate.IsSeeker(principal), RemoveOwnPhotoSql);
        if (blocked) return SocialHttp.Error(SocialErrorTypes.PhotosMinimum);
        await deletions.RunNowAsync(cleared);
        if (rows.Count > 0) await PhotoCleanup.TryDeleteAsync(photoService, rows[0].OldPath, PhotoCleanup.Logger(sp));

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null) return NotFoundResponse("User not found");
        return OkResponse(await UsersHandlers.BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }

    public static Task<IResult> GetMyPhotos(ClaimsPrincipal principal, IRateLimitService limiter, HttpContext http, UserPhotosService photos)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => OkResponse(await photos.ListAsync(me)));

    public static async Task<IResult> PutMyPhotos(
        IFormFile? new1, IFormFile? new2, IFormFile? new3, [FromForm] string? plan, ClaimsPrincipal principal, IUnitOfWork unitOfWork, IPhotoService photoService,
        UserPhotosService photos, CloudinaryDeletionQueue deletions, ApplicationDbContext db, IMemoryCache cache, IUsernameService usernames)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var byName = new Dictionary<string, IFormFile>(StringComparer.Ordinal);
        if (new1 != null) byName["new1"] = new1;
        if (new2 != null) byName["new2"] = new2;
        if (new3 != null) byName["new3"] = new3;
        var parsed = UserPhotoPlan.Parse(plan, byName.Keys);
        if (parsed.ErrorType is { } planError) return SocialHttp.Error(planError);
        var items = parsed.Items!;
        foreach (var item in items.Where(i => i.NewKey != null))
            if (PhotoUpload.Check(byName[item.NewKey!]) is { } bad) return bad;
        var existing = items.Where(i => i.ExistingId != null).Select(i => i.ExistingId!.Value).ToList();
        if (!await photos.OwnsAllAsync(userId, existing)) return SocialHttp.Error(SocialErrorTypes.PhotoPlanInvalid);

        var uploaded = new Dictionary<string, NewPhoto>(StringComparer.Ordinal);
        // Every new photo is checked, so one answer names all the refused ones.
        var rejected = new List<string>();
        UserPhotosApply applied;
        try
        {
            foreach (var key in items.Where(i => i.NewKey != null).Select(i => i.NewKey!))
            {
                var file = byName[key];
                using var stream = file.OpenReadStream();
                try
                {
                    var (url, path) = await photoService.SaveProfilePhotoAsync(stream, file.FileName, userId);
                    uploaded[key] = new NewPhoto(url, path);
                }
                catch (PhotoRejectedException)
                {
                    rejected.Add(key);
                }
            }
            if (rejected.Count > 0) throw new PhotoRejectedException(rejected);
            applied = await photos.ApplyBatchAsync(userId, items, uploaded);
        }
        catch
        {
            await deletions.DiscardAsync(uploaded.Values.Select(p => p.FilePath).ToList());
            throw;
        }
        if (applied.ErrorType is { } refused)
        {
            await deletions.DiscardAsync(uploaded.Values.Select(p => p.FilePath).ToList());
            return SocialHttp.Error(refused);
        }

        await deletions.RunNowAsync(applied.Deletions);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null) return NotFoundResponse("User not found");
        return OkResponse(await UsersHandlers.BuildUserDtoAsync(user, unitOfWork, cache, usernames));
    }
}
