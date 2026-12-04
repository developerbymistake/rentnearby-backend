using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Owner.Be3;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class AdminStayJobHandlers
{
    private const string JobNotFound = "Job not found";
    private const string UnknownList = "Unknown list";
    private const string ItemNotFound = "Item not found";
    private const string StatusAll = "All";

    private static IResult NameTaken() => ConflictResponse("Name already exists");

    // ---- Jobs ----

    public static async Task<IResult> GetJobs(
        IUnitOfWork unitOfWork, Guid? districtId, int page = 1, int pageSize = 20, string status = StayJobStatuses.Active)
    {
        if (status != StatusAll && !StayJobStatuses.All.Contains(status)) return BadRequestResponse("Invalid status");
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        var (items, hasMore) = await unitOfWork.StayJobs.GetAdminPagedAsync(
            status == StatusAll ? null : status, districtId, page, pageSize);
        return OkResponse(new { items, hasMore });
    }

    // An Inactive job closes too (else a re-bought Plus would bring it back); an open job leaving frees a plan slot at once.
    public static async Task<IResult> CloseJob(
        Guid id, IUnitOfWork unitOfWork, ApplicationDbContext db, IPlanEntitlementService entitlements, IOwnerNotifier notifier,
        IInboxPush inbox)
    {
        var job = await unitOfWork.StayJobs.GetByIdAsync(id);
        if (job == null) return NotFoundResponse(JobNotFound);

        if (job.Status is StayJobStatuses.Active or StayJobStatuses.Inactive)
        {
            var role = await RoleNameAsync(db, job.JobRoleId);
            await InStayLockAsync(job, unitOfWork, db, entitlements, notifier, async () =>
            {
                var now = DateTime.UtcNow;
                job.Status = StayJobStatuses.Closed;
                job.ClosedAt = now;
                job.UpdatedAt = now;
                await inbox.StageOnceAsync([InboxPushCopy.JobClosed(job.UserId, job.Id, role)]);
            });
            inbox.Wake();
        }

        return OkResponse(new { success = true });
    }

    public static async Task<IResult> DeleteJob(
        Guid id, IUnitOfWork unitOfWork, ApplicationDbContext db, IPlanEntitlementService entitlements, IOwnerNotifier notifier,
        IInboxPush inbox)
    {
        var job = await unitOfWork.StayJobs.GetByIdAsync(id);
        if (job == null) return NotFoundResponse(JobNotFound);

        var role = await RoleNameAsync(db, job.JobRoleId);
        async Task RemoveAsync()
        {
            await unitOfWork.StayJobs.DeleteAsync(job);
            await inbox.StageOnceAsync([InboxPushCopy.JobRemoved(job.UserId, job.Id, role)]);
        }

        if (job.Status is StayJobStatuses.Active or StayJobStatuses.Inactive)
        {
            await InStayLockAsync(job, unitOfWork, db, entitlements, notifier, RemoveAsync);
        }
        else
        {
            await unitOfWork.BeginTransactionAsync();
            try
            {
                await RemoveAsync();
                await unitOfWork.SaveChangesAsync();
                await unitOfWork.CommitTransactionAsync();
            }
            catch
            {
                await unitOfWork.RollbackTransactionAsync();
                throw;
            }
        }

        inbox.Wake();
        return NoContentResponse();
    }

    private static Task<string?> RoleNameAsync(ApplicationDbContext db, Guid jobRoleId)
        => db.JobRoles.AsNoTracking().Where(r => r.Id == jobRoleId).Select(r => (string?)r.Name).FirstOrDefaultAsync();

    // Same shape as the owner close: stay row lock, the change, plan jobs re-applied, notice cleared when nothing is inactive.
    private static async Task InStayLockAsync(
        StayJob job, IUnitOfWork unitOfWork, ApplicationDbContext db, IPlanEntitlementService entitlements, IOwnerNotifier notifier, Func<Task> change)
    {
        await unitOfWork.BeginTransactionAsync();
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"StayListings\" WHERE \"Id\" = {job.StayListingId} FOR UPDATE");
            await change();
            await unitOfWork.SaveChangesAsync();
            var limits = await entitlements.GetLimitsAsync(job.UserId, ListingKinds.Stay);
            await PlanRows.ApplyJobsAsync(db, job.UserId, limits.JobsPosts, limits.PaymentEnabled);
            await OwnerHiddenCounts.ClearStayNoticeIfNothingHiddenAsync(db, notifier, job.UserId);
            await unitOfWork.CommitTransactionAsync();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
    }

    // ---- Lookups (all rows, active or not) ----

    public static async Task<IResult> GetAllLookups(ApplicationDbContext db)
        => OkResponse(await StayJobHandlers.LoadLookupsAsync(db, activeOnly: false));

    public static async Task<IResult> CreateLookup(
        string kind, UpsertJobLookupRequest request, IValidator<UpsertJobLookupRequest> validator, ApplicationDbContext db, IMemoryCache cache)
    {
        if (!StayJobLookupKinds.All.Contains(kind)) return BadRequestResponse(UnknownList);

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        return kind switch
        {
            StayJobLookupKinds.Departments => await CreateAsync(db.JobDepartments, kind, request, db, cache),
            StayJobLookupKinds.Roles => await CreateAsync(db.JobRoles, kind, request, db, cache),
            StayJobLookupKinds.JobTypes => await CreateAsync(db.JobTypes, kind, request, db, cache),
            StayJobLookupKinds.ShiftTypes => await CreateAsync(db.JobShiftTypes, kind, request, db, cache),
            _ => await CreateAsync(db.JobSalaryTypes, kind, request, db, cache),
        };
    }

    public static async Task<IResult> UpdateLookup(
        string kind, Guid id, UpsertJobLookupRequest request, IValidator<UpsertJobLookupRequest> validator, ApplicationDbContext db, IMemoryCache cache)
    {
        if (!StayJobLookupKinds.All.Contains(kind)) return BadRequestResponse(UnknownList);

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        return kind switch
        {
            StayJobLookupKinds.Departments => await UpdateAsync(db.JobDepartments, id, request, db, cache),
            StayJobLookupKinds.Roles => await UpdateAsync(db.JobRoles, id, request, db, cache),
            StayJobLookupKinds.JobTypes => await UpdateAsync(db.JobTypes, id, request, db, cache),
            StayJobLookupKinds.ShiftTypes => await UpdateAsync(db.JobShiftTypes, id, request, db, cache),
            _ => await UpdateAsync(db.JobSalaryTypes, id, request, db, cache),
        };
    }

    // Hard delete only while unused; otherwise the admin turns it off with IsActive.
    public static async Task<IResult> DeleteLookup(string kind, Guid id, ApplicationDbContext db, IMemoryCache cache)
    {
        if (!StayJobLookupKinds.All.Contains(kind)) return BadRequestResponse(UnknownList);

        var inUse = kind switch
        {
            StayJobLookupKinds.Departments => await db.StayJobs.AnyAsync(j => j.JobDepartmentId == id)
                || await db.JobRoles.AnyAsync(r => r.JobDepartmentId == id),
            StayJobLookupKinds.Roles => await db.StayJobs.AnyAsync(j => j.JobRoleId == id),
            StayJobLookupKinds.JobTypes => await db.StayJobs.AnyAsync(j => j.JobTypeId == id),
            StayJobLookupKinds.ShiftTypes => await db.StayJobs.AnyAsync(j => j.JobShiftTypeId == id),
            _ => await db.StayJobs.AnyAsync(j => j.JobSalaryTypeId == id),
        };

        return kind switch
        {
            StayJobLookupKinds.Departments => await DeleteAsync(db.JobDepartments, id, inUse, db, cache),
            StayJobLookupKinds.Roles => await DeleteAsync(db.JobRoles, id, inUse, db, cache),
            StayJobLookupKinds.JobTypes => await DeleteAsync(db.JobTypes, id, inUse, db, cache),
            StayJobLookupKinds.ShiftTypes => await DeleteAsync(db.JobShiftTypes, id, inUse, db, cache),
            _ => await DeleteAsync(db.JobSalaryTypes, id, inUse, db, cache),
        };
    }

    // Roles must name an existing department; names are unique per kind (roles: within the department).
    private static async Task<IResult?> CheckRoleAndNameAsync<T>(
        DbSet<T> set, Guid? excludeId, string name, UpsertJobLookupRequest request, ApplicationDbContext db)
        where T : JobLookupBase
    {
        var lower = name.ToLower();
        if (typeof(T) == typeof(JobRole))
        {
            var deptId = request.JobDepartmentId;
            if (deptId == null || deptId == Guid.Empty || !await db.JobDepartments.AnyAsync(d => d.Id == deptId.Value))
                return BadRequestResponse("Pick a department");
            if (await db.JobRoles.AnyAsync(r => r.JobDepartmentId == deptId.Value && r.Name.ToLower() == lower && r.Id != excludeId))
                return NameTaken();
            return null;
        }

        if (await set.AnyAsync(x => x.Name.ToLower() == lower && x.Id != excludeId))
            return NameTaken();
        return null;
    }

    private static async Task<IResult> CreateAsync<T>(
        DbSet<T> set, string kind, UpsertJobLookupRequest request, ApplicationDbContext db, IMemoryCache cache)
        where T : JobLookupBase, new()
    {
        var name = request.Name.Trim();
        var error = await CheckRoleAndNameAsync(set, null, name, request, db);
        if (error != null) return error;

        var now = DateTime.UtcNow;
        var item = new T
        {
            Id = Guid.NewGuid(),
            Name = name,
            SortOrder = request.SortOrder,
            IsActive = request.IsActive,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (item is JobRole role) role.JobDepartmentId = request.JobDepartmentId!.Value;

        set.Add(item);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return NameTaken(); }
        cache.Remove(StayJobHandlers.LookupsCacheKey);

        return CreatedResponse(StayJobHandlers.ToItem(item), $"/api/v1/admin/stay-jobs/lookups/{kind}/{item.Id}");
    }

    private static async Task<IResult> UpdateAsync<T>(
        DbSet<T> set, Guid id, UpsertJobLookupRequest request, ApplicationDbContext db, IMemoryCache cache)
        where T : JobLookupBase
    {
        var item = await set.FirstOrDefaultAsync(x => x.Id == id);
        if (item == null) return NotFoundResponse(ItemNotFound);

        var name = request.Name.Trim();
        var error = await CheckRoleAndNameAsync(set, id, name, request, db);
        if (error != null) return error;

        if (item is JobRole moved && moved.JobDepartmentId != request.JobDepartmentId
            && await db.StayJobs.AnyAsync(j => j.JobRoleId == id))
            return ConflictResponse("In use. Turn it off instead.", StayJobErrorTypes.JobLookupInUse);

        item.Name = name;
        item.SortOrder = request.SortOrder;
        item.IsActive = request.IsActive;
        item.UpdatedAt = DateTime.UtcNow;
        if (item is JobRole role) role.JobDepartmentId = request.JobDepartmentId!.Value;

        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return NameTaken(); }
        cache.Remove(StayJobHandlers.LookupsCacheKey);

        return OkResponse(StayJobHandlers.ToItem(item));
    }

    private static async Task<IResult> DeleteAsync<T>(DbSet<T> set, Guid id, bool inUse, ApplicationDbContext db, IMemoryCache cache)
        where T : JobLookupBase
    {
        var item = await set.FirstOrDefaultAsync(x => x.Id == id);
        if (item == null) return NotFoundResponse(ItemNotFound);
        if (inUse) return ConflictResponse("In use. Turn it off instead.", StayJobErrorTypes.JobLookupInUse);
        if (DataSeeder.IsSeededJobLookup(id))
            return ConflictResponse("Built-in. Turn it off instead.", StayJobErrorTypes.JobLookupInUse);

        set.Remove(item);
        await db.SaveChangesAsync();
        cache.Remove(StayJobHandlers.LookupsCacheKey);

        return NoContentResponse();
    }
}
