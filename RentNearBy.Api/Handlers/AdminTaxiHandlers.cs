using System.Security.Claims;
using FluentValidation;
using Mapster;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Api.Handlers.TaxiRequests;
using RentNearBy.Api.Handlers.Owner;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using StackExchange.Redis;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminTaxiHandlers
{
    private const string VehicleTypesCacheKey = "taxi_vehicle_types";
    private static readonly TimeSpan VehicleTypesCacheTtl = TimeSpan.FromHours(24);
    private const string TaxiNotFound = "Taxi not found";
    private const string StatusAll = "All";

    private static IResult Concurrent() =>
        ConflictResponse("This taxi was just modified by another request. Please retry.", "CONCURRENT_UPDATE");

    // The licence is decrypted on the detail endpoint only (includeLicence); the list carries DOB and age.
    private static AdminTaxiDto ToAdminTaxiDto(TaxiListing taxi, IIdentityCipher cipher, bool includeLicence, ILogger logger)
    {
        var dto = taxi.Adapt<TaxiOwnerDto>().Adapt<AdminTaxiDto>();
        dto.UserId = taxi.UserId;
        dto.OwnerName = taxi.User?.Name;
        dto.OwnerPhone = taxi.User?.PhoneNumber;
        dto.IsDeleted = taxi.IsDeleted;
        if (includeLicence)
        {
            var licence = TaxiHandlers.ReadLicence(cipher, taxi.DrivingLicenceNumberEnc, taxi.Id, logger);
            dto.DrivingLicenceNumber = licence == null ? null : TaxiIdentityRules.FormatDl(licence);
        }
        dto.DateOfBirth = TaxiIdentityRules.FormatDob(taxi.DateOfBirth);
        dto.Age = TaxiIdentityRules.AgeOn(taxi.DateOfBirth, TaxiIdentityRules.TodayIst());
        dto.RatingAverage = AdminTaxiRequestRules.RatingAverage(taxi.RatingSum, taxi.RatingCount);
        dto.RatingCount = taxi.RatingCount;
        dto.RidesCompleted = taxi.RidesCompleted;
        AddPhotos(dto, taxi);
        return dto;
    }

    // Proof (plate) first, then every Display photo in order (the cover column when the list is not loaded); a missing one is left out.
    public static void AddPhotos(AdminTaxiDto dto, TaxiListing taxi)
    {
        dto.Photos.Clear();
        if (taxi.PlatePhotoUrl != null) dto.Photos.Add(new(TaxiPhotoRules.ProofKind, TaxiPhotoRules.ProofLabel, taxi.PlatePhotoUrl));
        if (taxi.Photos.Count > 0)
            foreach (var p in taxi.Photos.OrderBy(p => p.PhotoOrder)) dto.Photos.Add(new(TaxiPhotoRules.DisplayKind, TaxiPhotoRules.DisplayLabel, p.PhotoUrl));
        else if (taxi.DisplayPhotoUrl != null) dto.Photos.Add(new(TaxiPhotoRules.DisplayKind, TaxiPhotoRules.DisplayLabel, taxi.DisplayPhotoUrl));
    }

    private static async Task<List<AdminTaxiDto>> WithReportCountsAsync(
        IReadOnlyList<TaxiListing> taxis, IUnitOfWork unitOfWork, IIdentityCipher cipher, bool includeLicence, ILogger logger)
    {
        var counts = taxis.Count == 0
            ? new Dictionary<Guid, int>()
            : await unitOfWork.ListingReports.GetPendingCountsForListingsAsync(taxis.Select(t => t.Id).ToList(), ListingKinds.Taxi);
        return taxis.Select(t =>
        {
            var dto = ToAdminTaxiDto(t, cipher, includeLicence, logger);
            dto.PendingReportCount = counts.GetValueOrDefault(t.Id);
            return dto;
        }).ToList();
    }

    public static async Task<IResult> GetTaxis(
        IUnitOfWork unitOfWork, IIdentityCipher cipher, ILoggerFactory loggerFactory,
        int page = 1, int pageSize = 20, string status = TaxiStatuses.PendingReview)
    {
        if (status != StatusAll && !TaxiStatuses.All.Contains(status)) return BadRequestResponse("Invalid status");
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        var result = await unitOfWork.Taxis.GetAdminPagedAsync(status, page, pageSize);
        var items = await WithReportCountsAsync(
            result.Items, unitOfWork, cipher, includeLicence: false, loggerFactory.CreateLogger(nameof(AdminTaxiHandlers)));
        return OkResponse(new { items, hasMore = result.HasMore });
    }

    // Survives IsDeleted so a reported taxi can still be reviewed after it was deleted.
    public static async Task<IResult> GetTaxiById(
        Guid id, IUnitOfWork unitOfWork, IIdentityCipher cipher, ILoggerFactory loggerFactory, ApplicationDbContext db, ICityResolver resolver,
        RentNearBy.Infrastructure.Services.Owner.Be4.AdminOwnerReads? ownerReads = null, IPlanEntitlementService? entitlements = null)
    {
        var taxi = await unitOfWork.Taxis.GetByIdForAdminAsync(id);
        if (taxi == null) return NotFoundResponse(TaxiNotFound);
        var items = await WithReportCountsAsync(
            [taxi], unitOfWork, cipher, includeLicence: true, loggerFactory.CreateLogger(nameof(AdminTaxiHandlers)));
        var dto = items[0];

        await TaxiRouteCityKeys.FillNamesAsync(dto.Routes, resolver);
        dto.OffersMissed = await AdminTaxiRequestQueries.DriverMissedOffers(db, id).CountAsync();
        dto.OffersAccepted = await AdminTaxiRequestQueries.DriverAnsweredOffers(db, id).CountAsync();
        var hasToken = await db.DeviceTokens.AsNoTracking().AnyAsync(t => t.UserId == taxi.UserId && t.IsValid);
        dto.RingReady = AdminTaxiRequestRules.RingReady(taxi, hasToken);
        // Owner roles A4 (o_pl_19): hidden routes are shown to the admin with their flag, plus the plan line.
        if (ownerReads != null && entitlements != null)
        {
            dto.PlanRows = await ownerReads.TaxiRowsAsync(taxi.Id);
            var limits = await entitlements.GetLimitsAsync(taxi.UserId, ListingKinds.Taxi);
            dto.PlanState = RentNearBy.Core.Models.Owner.AdminPlanStateRules.Line(limits, dto.PlanRows.Routes.Count(r => r.HiddenByPlan));
        }
        return OkResponse(dto);
    }

    private static NotificationEvent BuildTaxiNotification(Guid userId, string type, string title, string body) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = userId,
        Type = type,
        Title = title,
        Body = body,
        ActionRoute = UserNotificationRoutes.MyTaxi,
        CreatedAt = DateTime.UtcNow,
    };

    private static Guid? GetAdminId(ClaimsPrincipal principal)
        => Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var adminId) ? adminId : null;

    public static async Task<IResult> ApproveTaxi(
        Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db, IServiceProvider sp,
        IPlanEntitlementService entitlements, IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher)
    {
        var taxi = await unitOfWork.Taxis.GetByIdAsync(id);
        if (taxi == null || taxi.IsDeleted) return NotFoundResponse(TaxiNotFound);
        if (taxi.Status != TaxiStatuses.PendingReview)
            return BadRequestResponse("This request has already been resolved");

        var limits = await entitlements.GetLimitsAsync(taxi.UserId, ListingKinds.Taxi);

        var ownerActive = await db.Users.AnyAsync(u => u.Id == taxi.UserId && u.IsActive);

        await unitOfWork.BeginTransactionAsync();
        try
        {
            var now = DateTime.UtcNow;
            // The first approval turns the taxi on (D-33 superseded 2026-11-24); a re-approval keeps the driver's switch.
            // A suspended driver's taxi stays off (reactivation does not turn it on, D-13).
            taxi.IsAvailable = ListingSwitchRules.TaxiAvailableAfterApproval(taxi.EverApproved, ownerActive, taxi.IsAvailable);
            taxi.Status = TaxiStatuses.Approved;
            taxi.EverApproved = true;
            taxi.PriorityRank = limits.PriorityRank;
            taxi.IsFeatured = limits.IsFeatured;
            taxi.RejectedReason = null;
            taxi.ReviewedAt = now;
            taxi.ReviewedByAdminId = GetAdminId(principal);
            taxi.UpdatedAt = now;
            await unitOfWork.Taxis.UpdateAsync(taxi);

            var notification = BuildTaxiNotification(taxi.UserId, NotificationTypes.TaxiApproved,
                "Your taxi is now live", "Your taxi has been approved and is now live.");
            db.NotificationEvents.Add(notification);

            try
            {
                await unitOfWork.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                await unitOfWork.RollbackTransactionAsync();
                return Concurrent();
            }

            await unitOfWork.CommitTransactionAsync();

            await TaxiCache.InvalidateAsync(sp.GetService<IConnectionMultiplexer>(), taxi.DistrictId);

            await AdminHandlers.SendGoLiveNotificationAsync(hubContext, publisher, notification);

            return OkResponse(new { success = true });
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
    }

    // A PendingReview taxi was never in the public caches, so rejecting it busts nothing.
    // D-15 / FB-25: rejecting the re-review of a once-approved taxi closes the offers it could still be chosen for (bookings stay),
    // inside the transaction before the listing write (lock order request -> driver listing), and tells the travellers after commit.
    public static async Task<IResult> RejectTaxi(
        Guid id, RejectGoLiveRequest request, IValidator<RejectGoLiveRequest> validator,
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db,
        IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher, TaxiRequestClosure taxiRequests)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var taxi = await unitOfWork.Taxis.GetByIdAsync(id);
        if (taxi == null || taxi.IsDeleted) return NotFoundResponse(TaxiNotFound);
        if (taxi.Status != TaxiStatuses.PendingReview)
            return BadRequestResponse("This request has already been resolved");

        TaxiClosureResult? taxiSignals = null;
        await unitOfWork.BeginTransactionAsync();
        try
        {
            if (taxi.EverApproved) taxiSignals = await taxiRequests.ListingTakenDownAsync(db, taxi.Id);

            var now = DateTime.UtcNow;
            taxi.Status = TaxiStatuses.Rejected;
            taxi.RejectedReason = request.Reason;
            taxi.ReviewedAt = now;
            taxi.ReviewedByAdminId = GetAdminId(principal);
            taxi.UpdatedAt = now;
            await unitOfWork.Taxis.UpdateAsync(taxi);

            var notification = BuildTaxiNotification(taxi.UserId, NotificationTypes.TaxiRejected,
                "Your taxi was not approved", $"Your taxi was rejected. Reason: {request.Reason}");
            db.NotificationEvents.Add(notification);

            try
            {
                await unitOfWork.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                await unitOfWork.RollbackTransactionAsync();
                return Concurrent();
            }

            await unitOfWork.CommitTransactionAsync();

            if (taxiSignals != null) await taxiRequests.AfterCommitAsync(taxiSignals, poolChanged: true);
            await AdminHandlers.SendGoLiveNotificationAsync(hubContext, publisher, notification);

            return OkResponse(new { success = true });
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
    }

    internal static void ApplyTaxiReportDetails(AdminListingReportDto dto, TaxiListing taxi)
    {
        dto.DistrictName = taxi.District?.Name;
        dto.CityName = taxi.City?.Name;
        dto.TaxiVehicleTypeName = taxi.VehicleType?.Name;
        dto.TaxiPlateDisplay = TaxiPlate.Format(taxi.NumberPlate);
        dto.TaxiSeats = taxi.Seats;
    }

    // Report takedown: the taxi goes back to Rejected, so the driver can fix it and resubmit for review.
    internal static Task<IResult> RejectReportedTaxiAsync(
        ListingReport report, string reason, Guid? adminId,
        IUnitOfWork unitOfWork, ApplicationDbContext db, IServiceProvider sp,
        IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher)
        => TakeDownCoreAsync(report.ListingId, reason, adminId, report.Id, unitOfWork, db, sp, hubContext, publisher);

    // Admin unpublish of a live taxi: the same takedown as a report, with no report to resolve.
    public static async Task<IResult> UnpublishTaxi(
        Guid id, RejectGoLiveRequest request, IValidator<RejectGoLiveRequest> validator,
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db, IServiceProvider sp,
        IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var taxi = await unitOfWork.Taxis.GetByIdAsync(id);
        if (taxi == null || taxi.IsDeleted) return NotFoundResponse(TaxiNotFound);
        if (taxi.Status != TaxiStatuses.Approved) return BadRequestResponse("Only a live taxi can be unpublished");

        return await TakeDownCoreAsync(id, request.Reason, GetAdminId(principal), null, unitOfWork, db, sp, hubContext, publisher);
    }

    private static async Task<IResult> TakeDownCoreAsync(
        Guid taxiId, string reason, Guid? adminId, Guid? reportId,
        IUnitOfWork unitOfWork, ApplicationDbContext db, IServiceProvider sp,
        IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher)
    {
        var taxi = await unitOfWork.Taxis.GetByIdAsync(taxiId);
        if (taxi == null || taxi.IsDeleted) return NotFoundResponse(TaxiNotFound);

        var taxiRequests = sp.GetRequiredService<TaxiRequestClosure>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            // Taxi requests are closed before the listing row is written, keeping the lock order request -> driver listing.
            var taxiSignals = await taxiRequests.ListingTakenDownAsync(db, taxi.Id);

            var now = DateTime.UtcNow;
            taxi.Status = TaxiStatuses.Rejected;
            taxi.RejectedReason = reason;
            taxi.ReviewedAt = now;
            taxi.ReviewedByAdminId = adminId;
            taxi.UpdatedAt = now;
            await unitOfWork.Taxis.UpdateAsync(taxi);

            var notification = BuildTaxiNotification(taxi.UserId, NotificationTypes.TaxiRejected,
                "Your taxi was taken down", $"Your taxi was taken down: {reason}");
            db.NotificationEvents.Add(notification);

            var tripChat = sp.GetRequiredService<ITripChatService>();
            var tripPosts = new List<TripChatPost>();
            IReadOnlyList<TripClosurePush> tripPushes;
            try
            {
                await unitOfWork.SaveChangesAsync();
                tripPushes = await TripHostGuards.CloseOnTakeDownAsync(db, tripChat, unitOfWork.TripEnquiries, ListingKinds.Taxi, taxi.Id, tripPosts);
            }
            catch (DbUpdateConcurrencyException)
            {
                await unitOfWork.RollbackTransactionAsync();
                return Concurrent();
            }

            if (reportId.HasValue)
                await unitOfWork.ListingReports.ResolveAsync(reportId.Value, adminId, "PostRejected");

            await unitOfWork.CommitTransactionAsync();

            await TripHostGuards.AfterTakeDownAsync(tripChat, sp.GetRequiredService<ITripNotifier>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("TripTakeDown"), tripPosts, tripPushes);
            await taxiRequests.AfterCommitAsync(taxiSignals, poolChanged: true);
            await TaxiCache.InvalidateAsync(sp.GetService<IConnectionMultiplexer>(), taxi.DistrictId);

            await AdminHandlers.SendGoLiveNotificationAsync(hubContext, publisher, notification);

            return OkResponse(new { success = true });
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
    }

    public const string ClearDisplayPhotoSql = """
        WITH old AS (
            SELECT "Id", "UserId", "DisplayPhotoPath", "DistrictId", "Status"
            FROM "TaxiListings"
            WHERE "Id" = @id AND NOT "IsDeleted" AND "DisplayPhotoUrl" IS NOT NULL
            FOR UPDATE
        )
        UPDATE "TaxiListings" t
        SET "DisplayPhotoUrl" = NULL, "DisplayPhotoPath" = NULL, "UpdatedAt" = now()
        FROM old
        WHERE t."Id" = old."Id"
        RETURNING old."UserId" AS "UserId", old."DisplayPhotoPath" AS "OldPath", old."DistrictId" AS "DistrictId", old."Status" AS "Status"
        """;

    private sealed class PhotoPathRow
    {
        public string FilePath { get; set; } = string.Empty;
    }

    private sealed class DisplayPhotoClearRow
    {
        public Guid UserId { get; set; }
        public string? OldPath { get; set; }
        public Guid? DistrictId { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    public const string DisplayPhotoRemovedTitle = "Your taxi photo was removed";
    public const string DisplayPhotoRemovedBody = "Your taxi photo did not meet our rules. Your taxi stays live; you can add a new photo.";

    // Removes every display photo (cover column and the list; the taxi stays live, no review); the proof is untouched. Files go after the commit.
    public static async Task<IResult> RemoveDisplayPhoto(
        Guid id, IUnitOfWork unitOfWork, ApplicationDbContext db, IPhotoService photoService, IServiceProvider sp,
        IHubContext<NotificationHub> hubContext, IRabbitMqPublisher publisher)
    {
        DisplayPhotoClearRow? cleared;
        List<string> listPaths = [];
        NotificationEvent? notification = null;
        await unitOfWork.BeginTransactionAsync();
        try
        {
            cleared = (await db.Database.SqlQueryRaw<DisplayPhotoClearRow>(ClearDisplayPhotoSql,
                    new Npgsql.NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = id })
                .ToListAsync()).FirstOrDefault();
            if (cleared != null)
            {
                listPaths = (await db.Database.SqlQueryRaw<PhotoPathRow>(
                        "DELETE FROM \"TaxiPhotos\" WHERE \"TaxiListingId\" = {0} RETURNING \"FilePath\"", id).ToListAsync())
                    .Select(r => r.FilePath).ToList();
                notification = BuildTaxiNotification(cleared.UserId, NotificationTypes.DriverPhotoRemoved,
                    DisplayPhotoRemovedTitle, DisplayPhotoRemovedBody);
                db.NotificationEvents.Add(notification);
                await unitOfWork.SaveChangesAsync();
                await unitOfWork.CommitTransactionAsync();
            }
            else await unitOfWork.RollbackTransactionAsync();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
        if (cleared == null) return NotFoundResponse("No display photo");

        foreach (var path in listPaths.Append(cleared.OldPath).Where(x => x != null).Distinct())
            await PhotoCleanup.TryDeleteAsync(photoService, path, PhotoCleanup.Logger(sp));
        if (cleared.Status == TaxiStatuses.Approved)
            await TaxiCache.InvalidateAsync(sp.GetService<IConnectionMultiplexer>(), cleared.DistrictId);
        await AdminHandlers.SendGoLiveNotificationAsync(hubContext, publisher, notification!);
        return NoContentResponse();
    }

    // Soft delete, same as the driver's DeleteMine: plate photo removed, pending reports auto-resolved.
    // Soft delete: the owner's path exactly (FB-09): closure first, purge seam in the transaction; photos after commit.
    public static async Task<IResult> DeleteTaxi(
        Guid id, IUnitOfWork unitOfWork, IServiceProvider sp, ITripEnquiryClosure tripClosure, ApplicationDbContext db,
        IOwnerListingPurge ownerPurge, IListingPurgeService listingPurge)
    {
        var taxi = await unitOfWork.Taxis.GetByIdAsync(id);
        if (taxi == null || taxi.IsDeleted) return NotFoundResponse(TaxiNotFound);

        var removed = await ListingRemoval.SoftDeleteTaxiAsync(taxi, unitOfWork, db, tripClosure, ownerPurge, listingPurge, sp);
        return removed.Concurrent ? Concurrent() : NoContentResponse();
    }

    // ---- Vehicle types. The public GET (active only) feeds the driver's picker. ----

    private static List<TaxiVehicleTypeDto> Ordered(IEnumerable<TaxiVehicleType> types) => types
        .OrderBy(t => TaxiVehicleCategories.SortOf(t.Category))
        .ThenBy(t => t.SortOrder)
        .ThenBy(t => t.Name)
        .Select(t => t.Adapt<TaxiVehicleTypeDto>())
        .ToList();

    public static async Task<IResult> GetVehicleTypes(IUnitOfWork unitOfWork, IMemoryCache cache)
    {
        if (!cache.TryGetValue(VehicleTypesCacheKey, out List<TaxiVehicleTypeDto>? cached) || cached == null)
        {
            cached = Ordered(await unitOfWork.TaxiVehicleTypes.GetActiveAsync());
            cache.Set(VehicleTypesCacheKey, cached, VehicleTypesCacheTtl);
        }
        return OkResponse(cached);
    }

    // Admin list: every row, inactive included.
    public static async Task<IResult> GetAllVehicleTypes(IUnitOfWork unitOfWork)
        => OkResponse(Ordered(await unitOfWork.TaxiVehicleTypes.GetAllAsync()));

    public static async Task<IResult> CreateVehicleType(
        CreateTaxiVehicleTypeRequest request, IValidator<CreateTaxiVehicleTypeRequest> validator,
        IUnitOfWork unitOfWork, IMemoryCache cache, ApplicationDbContext db)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var newName = request.Name.Trim();
        if (await db.TaxiVehicleTypes.AnyAsync(t => t.Name.ToLower() == newName.ToLower()))
            return ConflictResponse("A vehicle type with this name already exists");

        var type = new TaxiVehicleType
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Category = request.Category.Trim(),
            DefaultSeats = request.DefaultSeats,
            SortOrder = request.SortOrder,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        };
        await unitOfWork.TaxiVehicleTypes.AddAsync(type);
        try { await unitOfWork.SaveChangesAsync(); }
        catch (DbUpdateException) { return ConflictResponse("A vehicle type with this name already exists"); }

        cache.Remove(VehicleTypesCacheKey);

        return CreatedResponse(type.Adapt<TaxiVehicleTypeDto>(), $"/api/v1/admin/taxis/vehicle-types/{type.Id}");
    }

    public static async Task<IResult> UpdateVehicleType(
        Guid id, UpdateTaxiVehicleTypeRequest request, IValidator<UpdateTaxiVehicleTypeRequest> validator,
        IUnitOfWork unitOfWork, IMemoryCache cache, ApplicationDbContext db)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var type = await unitOfWork.TaxiVehicleTypes.GetByIdAsync(id);
        if (type == null) return NotFoundResponse("Vehicle type not found");

        if (request.Name != null)
        {
            var renamed = request.Name.Trim();
            if (await db.TaxiVehicleTypes.AnyAsync(t => t.Id != id && t.Name.ToLower() == renamed.ToLower()))
                return ConflictResponse("A vehicle type with this name already exists");
            type.Name = renamed;
        }
        if (request.Category != null) type.Category = request.Category.Trim();
        if (request.DefaultSeats != null) type.DefaultSeats = request.DefaultSeats == 0 ? null : request.DefaultSeats;
        if (request.SortOrder != null) type.SortOrder = request.SortOrder.Value;
        if (request.IsActive != null) type.IsActive = request.IsActive.Value;

        await unitOfWork.TaxiVehicleTypes.UpdateAsync(type);
        try { await unitOfWork.SaveChangesAsync(); }
        catch (DbUpdateException) { return ConflictResponse("A vehicle type with this name already exists"); }

        cache.Remove(VehicleTypesCacheKey);

        return OkResponse(type.Adapt<TaxiVehicleTypeDto>());
    }

    // Seeded rows come back on the next start if deleted, so they can only be switched off. Custom rows
    // delete only when no taxi (deleted ones included, FK Restrict) references them.
    public static async Task<IResult> DeleteVehicleType(Guid id, IUnitOfWork unitOfWork, IMemoryCache cache, ApplicationDbContext db)
    {
        var type = await unitOfWork.TaxiVehicleTypes.GetByIdAsync(id);
        if (type == null) return NotFoundResponse("Vehicle type not found");

        if (TaxiVehicleTypeSeed.IsSeeded(id))
            return BadRequestResponse("Seeded vehicle types can only be switched off");
        if (await db.TaxiListings.AnyAsync(t => t.VehicleTypeId == id))
            return BadRequestResponse("Cannot delete a vehicle type used by taxis", TaxiErrorTypes.TaxiVehicleTypeInUse);

        await unitOfWork.TaxiVehicleTypes.DeleteAsync(type);
        await unitOfWork.SaveChangesAsync();

        cache.Remove(VehicleTypesCacheKey);

        return NoContentResponse();
    }
}
