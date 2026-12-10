using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.FaceWorker;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

// Admin review of photo checks (BE-ADMIN). Logs hold ids and states only: never a path, a signed URL, a reason chip, an embedding or a coordinate.
public sealed class FaceReviewService(
    ApplicationDbContext db, Lazy<IFacePhotoStore> store, FaceDeletionQueue deletions, IFaceAdminAudit audit, IFaceCheckSettler settler,
    IFaceEmbeddingModelResolver models, IOptions<FaceAdminOptions> options, FaceStageOptions stage, ILogger<FaceReviewService> logger) : IFaceReviewService
{
    private FaceAdminOptions Options => options.Value;

    public async Task<FaceAdminResult<FaceReviewPageDto>> ListAsync(string status, string? cursor, int limit, CancellationToken ct)
    {
        var pending = status == FaceAdminRules.StatusPending;
        var take = FaceAdminRules.PageOf(limit, Options.PageSize);
        var args = new List<NpgsqlParameter> { new("take", NpgsqlDbType.Integer) { Value = take + 1 } };
        string sql;
        if (string.IsNullOrEmpty(cursor)) sql = pending ? FaceAdminSql.PendingFirstSql : FaceAdminSql.DoneFirstSql;
        else
        {
            if (!KeysetCursor.TryDecode(cursor, out var at, out var id)) return FaceAdminResult<FaceReviewPageDto>.Invalid("InvalidCursor");
            args.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
            args.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id });
            sql = pending ? FaceAdminSql.PendingAfterSql : FaceAdminSql.DoneAfterSql;
        }
        if (!pending) args.Add(new NpgsqlParameter("days", NpgsqlDbType.Integer) { Value = Math.Max(1, Options.DoneWindowDays) });

        var rows = await db.Database.SqlQueryRaw<ListRow>(sql, args.Cast<object>().ToArray()).ToListAsync(ct);
        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;
        var now = DateTime.UtcNow;
        var items = page.Select(r => new FaceReviewRowDto
        {
            Id = r.Id,
            UserId = r.UserId,
            Name = r.Name,
            HomeCity = r.HomeCity,
            Flags = FaceAdminRules.Flags(r.DuplicateFlag, r.MockLocation, r.MatchScore, 0, Options, r.PhotoMismatch, Flat(r.Protrusion), r.LandmarkMismatch),
            AgeSeconds = Math.Max(0, (long)(now - Utc(r.CreatedAt)).TotalSeconds),
            State = r.State,
            Decision = r.Decision,
            CreatedAt = Utc(r.CreatedAt),
            DecidedAt = r.DecidedAt is { } d ? Utc(d) : null,
        }).ToList();
        string? next = null;
        if (hasMore)
        {
            var last = page[^1];
            next = KeysetCursor.Encode(pending ? Utc(last.CreatedAt) : Utc(last.DecidedAt ?? last.CreatedAt), last.Id);
        }
        return FaceAdminResult<FaceReviewPageDto>.Ok(new FaceReviewPageDto { Items = items, HasMore = hasMore, NextCursor = next });
    }

    public async Task<FaceAdminResult<FaceReviewDetailDto>> DetailAsync(Guid checkId, CancellationToken ct)
    {
        var row = (await db.Database.SqlQueryRaw<DetailRow>(FaceAdminSql.DetailSql, Uuid("id", checkId)).ToListAsync(ct)).FirstOrDefault();
        if (row is null) return FaceAdminResult<FaceReviewDetailDto>.NotFound();

        var frameUrls = new List<string>();
        if (row.State == FaceCheckStates.AwaitingAdmin && row.FramePaths.Length > 0)
        {
            await audit.WriteAsync(AdminAuditActions.FaceCheckView, AdminAuditActions.TargetFaceCheck, checkId, null, ct);
            try
            {
                foreach (var path in row.FramePaths) frameUrls.Add(store.Value.SignedUrl(row.UserId, path));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("face.admin.sign.failed {CheckId} {Error}", checkId, ex.GetType().Name);
                return FaceAdminResult<FaceReviewDetailDto>.Unavailable(FaceAdminRules.ErrorStoreUnavailable);
            }
        }

        var photos = await db.Database.SqlQueryRaw<PhotoRow>(FaceAdminSql.ProfilePhotosSql, Uuid("user", row.UserId)).ToListAsync(ct);
        var deviceAccounts = string.IsNullOrEmpty(row.DeviceHash) ? 0
            : (await db.Database.SqlQueryRaw<int>(FaceAdminSql.DeviceAccountsSql, new NpgsqlParameter("device", NpgsqlDbType.Varchar) { Value = row.DeviceHash }).ToListAsync(ct)).FirstOrDefault();
        var tries = (await db.Database.SqlQueryRaw<int>(FaceAdminSql.TriesTodaySql, Uuid("user", row.UserId)).ToListAsync(ct)).FirstOrDefault();

        FaceDuplicateDto? duplicate = null;
        if (row.DuplicateOfUserId is { } other)
        {
            var d = (await db.Database.SqlQueryRaw<DuplicateRow>(FaceAdminSql.DuplicateSql, Uuid("user", other)).ToListAsync(ct)).FirstOrDefault();
            if (d is not null) duplicate = new FaceDuplicateDto { UserId = d.UserId, Name = d.Name, PhoneMasked = PlanPurchaseService.MaskPhone(d.PhoneNumber), Verified = d.Verified };
        }

        var detail = new FaceReviewDetailDto
        {
            Id = row.Id,
            UserId = row.UserId,
            Name = row.Name,
            HomeCity = row.HomeCity,
            State = row.State,
            Decision = row.Decision,
            DecisionReason = row.DecisionReason,
            CreatedAt = Utc(row.CreatedAt),
            FinishedAt = row.FinishedAt is { } f ? Utc(f) : null,
            DecidedAt = row.DecidedAt is { } da ? Utc(da) : null,
            Flags = FaceAdminRules.Flags(row.DuplicateFlag, row.MockLocation, row.MatchScore, deviceAccounts, Options,
                row.NoFacePhotoIds.Length + row.NoMatchPhotoIds.Length > 0, Flat(row.Protrusion), row.LandmarkMismatch),
            FrameUrls = frameUrls,
            PhotoUrls = photos.Select(x => x.PhotoUrl).ToList(),
            PhotoChecks = photos.Select(x => FaceAdminRules.PhotoCheck(x.Id, row.PhotoIds, row.NoFacePhotoIds, row.NoMatchPhotoIds)).ToList(),
            Protrusion = row.Protrusion,
            UrlExpiresInSeconds = FaceAdminRules.UrlSeconds,
            MatchScore = row.MatchScore,
            SpoofScore = row.SpoofScore,
            Challenge = row.Challenge,
            ChallengePassed = row.ChallengePassed,
            IntegritySummary = row.IntegritySummary,
            ModelVersion = row.ModelVersion,
            Location = row.Latitude is { } lat && row.Longitude is { } lon
                ? new FaceLocationDto { Latitude = lat, Longitude = lon, AccuracyM = row.AccuracyM, Mock = row.MockLocation, IpCity = row.IpCity }
                : null,
            DeviceAccounts = deviceAccounts,
            Duplicate = duplicate,
            TriesToday = tries,
        };
        return FaceAdminResult<FaceReviewDetailDto>.Ok(detail);
    }

    public async Task<FaceAdminResult<bool>> ApproveAsync(Guid checkId, Guid? adminId, CancellationToken ct)
    {
        var facts = (await db.Database.SqlQueryRaw<ApproveFacts>(FaceAdminSql.ApproveFactsSql, Uuid("id", checkId)).ToListAsync(ct)).FirstOrDefault();
        if (facts is null) return await NotPendingAsync(checkId, FaceAdminRules.ErrorNotActionable, ct);
        if (facts.FramePaths.Length == 0) return FaceAdminResult<bool>.Conflict(FaceAdminRules.ErrorFramesGone);

        var current = models.Current();
        if (current is null) return FaceAdminResult<bool>.Unavailable(FaceAdminRules.ErrorModelsUnavailable);
        // A pass made by another model set must not be filed under this set's embedder name (the duplicate search never mixes versions).
        if (!FaceAdminRules.SameModelSet(facts.ModelVersion, current.ModelVersion)) return FaceAdminResult<bool>.Conflict(FaceAdminRules.ErrorModelChanged);

        string selfie;
        try
        {
            selfie = await store.Value.CopyToApprovedAsync(facts.UserId, facts.FramePaths[0], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.admin.approve.copy_failed {CheckId} {Error}", checkId, ex.GetType().Name);
            return FaceAdminResult<bool>.Unavailable(FaceAdminRules.ErrorStoreUnavailable);
        }

        List<DecisionRow> moved;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.SqlQueryRaw<Guid>(FaceAdminSql.LockUserSql, Uuid("user", facts.UserId)).ToListAsync(ct);
            moved = await db.Database.SqlQueryRaw<DecisionRow>(FaceAdminSql.ApproveSql,
                Uuid("id", checkId), Admin(adminId),
                new NpgsqlParameter("selfie", NpgsqlDbType.Varchar) { Value = selfie },
                new NpgsqlParameter("embeddingModel", NpgsqlDbType.Varchar) { Value = current.EmbeddingModel }).ToListAsync(ct);
            if (moved.Count == 0)
            {
                await tx.RollbackAsync(ct);
                await deletions.DiscardAsync([selfie], CancellationToken.None);
                return FaceAdminResult<bool>.Conflict(FaceAdminRules.ErrorAlreadyDecided);
            }
            await db.Database.ExecuteSqlRawAsync(FaceAdminSql.MarkRecheckSql, [Uuid("id", checkId)], ct);
            await audit.WriteAsync(AdminAuditActions.FaceApprove, AdminAuditActions.TargetFaceCheck, checkId, null, ct);
            await InboxPush.WriteOnceAsync(db, [FaceNoticeCopy.Verified(facts.UserId, checkId)], ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            await deletions.DiscardAsync([selfie], CancellationToken.None);
            throw;
        }
        await settler.SettleAsync(moved[0].UserId, checkId, moved[0].IdempotencyKey, FaceCheckStates.Approved);
        return FaceAdminResult<bool>.Ok(true);
    }

    public Task<FaceAdminResult<bool>> RejectAsync(Guid checkId, Guid? adminId, string reason, CancellationToken ct)
        => DecideAsync(checkId, adminId, FaceAdminSql.RejectSql, reason, AdminAuditActions.FaceReject, FaceCheckStates.AdminRejected, FaceNoticeCopy.Rejected, ct);

    public Task<FaceAdminResult<bool>> RetakeAsync(Guid checkId, Guid? adminId, string? note, CancellationToken ct)
        => DecideAsync(checkId, adminId, FaceAdminSql.RetakeSql, FaceAdminRules.Note(note), AdminAuditActions.FaceRetake, FaceCheckStates.Retake, FaceNoticeCopy.Retake, ct);

    private async Task<FaceAdminResult<bool>> DecideAsync(
        Guid checkId, Guid? adminId, string sql, string? reason, string auditAction, string newState, Func<Guid, Guid, InboxPushSpec> notice, CancellationToken ct)
    {
        List<DecisionRow> moved;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            moved = await db.Database.SqlQueryRaw<DecisionRow>(sql, Uuid("id", checkId), Admin(adminId),
                new NpgsqlParameter("reason", NpgsqlDbType.Varchar) { Value = (object?)reason ?? DBNull.Value }).ToListAsync(ct);
            if (moved.Count == 0)
            {
                await tx.RollbackAsync(ct);
                return await NotPendingAsync(checkId, FaceAdminRules.ErrorNotActionable, ct);
            }
            await audit.WriteAsync(auditAction, AdminAuditActions.TargetFaceCheck, checkId, reason, ct);
            await InboxPush.WriteOnceAsync(db, [notice(moved[0].UserId, checkId)], ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        await settler.SettleAsync(moved[0].UserId, checkId, moved[0].IdempotencyKey, newState);
        return FaceAdminResult<bool>.Ok(true);
    }

    public async Task<FaceAdminResult<bool>> DismissDuplicateAsync(Guid checkId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var rows = await db.Database.SqlQueryRaw<Guid>(FaceAdminSql.DismissSql, Uuid("id", checkId)).ToListAsync(ct);
            if (rows.Count == 0)
            {
                await tx.RollbackAsync(ct);
                return await NotPendingAsync(checkId, FaceAdminRules.ErrorNotFlagged, ct);
            }
            await audit.WriteAsync(AdminAuditActions.FaceDuplicateDismiss, AdminAuditActions.TargetFaceCheck, checkId, null, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        return FaceAdminResult<bool>.Ok(true);
    }

    public async Task<FaceAdminResult<FaceUserSummaryDto>> UserFaceAsync(Guid userId, CancellationToken ct)
    {
        var row = (await db.Database.SqlQueryRaw<UserFaceRow>(FaceAdminSql.UserFaceSql, Uuid("user", userId)).ToListAsync(ct)).FirstOrDefault();
        if (row is null) return FaceAdminResult<FaceUserSummaryDto>.NotFound();
        return FaceAdminResult<FaceUserSummaryDto>.Ok(new FaceUserSummaryDto
        {
            UserId = userId,
            Status = row.FaceStatus,
            VerifiedAt = row.FaceVerifiedAt is { } v ? Utc(v) : null,
            ApprovedByAdminId = row.ApprovedByAdminId,
            ApprovedByName = row.ApprovedByName,
            Reset = FaceAdminRules.IsReset(row.HasRecord, row.FaceStatus),
            HasSelfie = row.HasSelfie,
        });
    }

    public async Task<FaceAdminResult<FaceSelfieUrlDto>> SelfieUrlAsync(Guid userId, CancellationToken ct)
    {
        var path = (await db.Database.SqlQueryRaw<string>(FaceAdminSql.SelfiePathSql, Uuid("user", userId)).ToListAsync(ct)).FirstOrDefault();
        if (string.IsNullOrEmpty(path)) return FaceAdminResult<FaceSelfieUrlDto>.NotFound();
        await audit.WriteAsync(AdminAuditActions.FaceSelfieView, AdminAuditActions.TargetUser, userId, null, ct);
        string url;
        try
        {
            url = store.Value.SignedUrl(userId, path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.admin.owner.sign.failed {UserId} {Error}", userId, ex.GetType().Name);
            return FaceAdminResult<FaceSelfieUrlDto>.Unavailable(FaceAdminRules.ErrorStoreUnavailable);
        }
        return FaceAdminResult<FaceSelfieUrlDto>.Ok(new FaceSelfieUrlDto { Url = url, ExpiresInSeconds = FaceAdminRules.UrlSeconds });
    }

    public async Task<FaceAdminResult<bool>> ResetAsync(Guid userId, CancellationToken ct)
    {
        if (!(await db.Database.SqlQueryRaw<Guid>(FaceAdminSql.UserExistsSql, Uuid("user", userId)).ToListAsync(ct)).Any())
            return FaceAdminResult<bool>.NotFound();
        await ResetCoreAsync(userId, AdminAuditActions.FaceReset, ct);
        return FaceAdminResult<bool>.Ok(true);
    }

    internal async Task ResetCoreAsync(Guid userId, string auditAction, CancellationToken ct)
    {
        IReadOnlyList<DeletionRow> queued;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var user = Uuid("user", userId);
            await db.Database.ExecuteSqlRawAsync(UserPhotosService.ResetStatusSql, [user], ct);
            var frames = await db.Database.SqlQueryRaw<string>(UserPhotosService.PendingFramesSql, Uuid("user", userId)).ToListAsync(ct);
            await db.Database.ExecuteSqlRawAsync(UserPhotosService.RetakeSql, [Uuid("user", userId)], ct);
            queued = await deletions.EnqueueAsync(frames, ct);
            await audit.WriteAsync(auditAction, AdminAuditActions.TargetUser, userId, null, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        await deletions.RunNowAsync(queued, CancellationToken.None);
    }

    private async Task<FaceAdminResult<bool>> NotPendingAsync(Guid checkId, string stillWaitingType, CancellationToken ct)
    {
        var state = (await db.Database.SqlQueryRaw<string>(FaceAdminSql.StateSql, Uuid("id", checkId)).ToListAsync(ct)).FirstOrDefault();
        if (state is null) return FaceAdminResult<bool>.NotFound();
        return FaceAdminResult<bool>.Conflict(state == FaceCheckStates.AwaitingAdmin ? stillWaitingType : FaceAdminRules.ErrorAlreadyDecided);
    }

    private bool Flat(float? protrusion) => protrusion is { } p && p < stage.FlatnessMinProtrusion;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private static NpgsqlParameter Admin(Guid? id) => new("admin", NpgsqlDbType.Uuid) { Value = (object?)id ?? DBNull.Value };

    public sealed class ListRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? HomeCity { get; set; }
        public string State { get; set; } = string.Empty;
        public string? Decision { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? DecidedAt { get; set; }
        public bool DuplicateFlag { get; set; }
        public bool? MockLocation { get; set; }
        public float? MatchScore { get; set; }
        public bool PhotoMismatch { get; set; }
        public float? Protrusion { get; set; }
        public bool LandmarkMismatch { get; set; }
    }

    public sealed class PhotoRow
    {
        public Guid Id { get; set; }
        public string PhotoUrl { get; set; } = string.Empty;
    }

    public sealed class DetailRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? HomeCity { get; set; }
        public string State { get; set; } = string.Empty;
        public string? Decision { get; set; }
        public string? DecisionReason { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public DateTime? DecidedAt { get; set; }
        public float? MatchScore { get; set; }
        public float? SpoofScore { get; set; }
        public string Challenge { get; set; } = string.Empty;
        public bool? ChallengePassed { get; set; }
        public string? IntegritySummary { get; set; }
        public string ModelVersion { get; set; } = string.Empty;
        public bool DuplicateFlag { get; set; }
        public Guid? DuplicateOfUserId { get; set; }
        public string? DeviceHash { get; set; }
        public float? Latitude { get; set; }
        public float? Longitude { get; set; }
        public short? AccuracyM { get; set; }
        public bool? MockLocation { get; set; }
        public string? IpCity { get; set; }
        public string[] FramePaths { get; set; } = [];
        public Guid[] PhotoIds { get; set; } = [];
        public Guid[] NoFacePhotoIds { get; set; } = [];
        public Guid[] NoMatchPhotoIds { get; set; } = [];
        public float? Protrusion { get; set; }
        public bool LandmarkMismatch { get; set; }
    }

    public sealed class DuplicateRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhoneNumber { get; set; }
        public bool Verified { get; set; }
    }

    public sealed class ApproveFacts
    {
        public Guid UserId { get; set; }
        public string[] FramePaths { get; set; } = [];
        public string ModelVersion { get; set; } = string.Empty;
    }

    public sealed class DecisionRow
    {
        public Guid UserId { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public string ModelVersion { get; set; } = string.Empty;
    }

    public sealed class UserFaceRow
    {
        public string FaceStatus { get; set; } = string.Empty;
        public DateTime? FaceVerifiedAt { get; set; }
        public Guid? ApprovedByAdminId { get; set; }
        public string? ApprovedByName { get; set; }
        public bool HasRecord { get; set; }
        public bool HasSelfie { get; set; }
    }
}
