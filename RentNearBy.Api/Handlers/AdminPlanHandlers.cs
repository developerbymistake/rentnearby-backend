using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Infrastructure.Services.Owner;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Plan catalog CRUD. Features and prices are replaced as a set; writes are write-through to PlanCatalogCache.
// New plans need no code: every rule reads PlanFeatureKeys through IPlanEntitlementService.
public static class AdminPlanHandlers
{
    public static async Task<IResult> GetPlans(IUnitOfWork unitOfWork, ApplicationDbContext db, string? featureKey = null)
    {
        if (featureKey != null && !PlanFeatures.IsValid(featureKey))
            return BadRequestResponse("Unknown featureKey");
        var plans = await unitOfWork.Plans.GetAllWithDetailsAsync(featureKey);
        var playPrices = await PlayPricesAsync(db);
        return OkResponse(plans.Select(p => ToDto(p, playPrices)).ToList());
    }

    public static async Task<IResult> CreatePlan(
        UpsertPlanRequest request, IValidator<UpsertPlanRequest> validator,
        IUnitOfWork unitOfWork, IPlanCatalogCache catalog, ApplicationDbContext db)
    {
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);
        if (request.Prices == null || request.Prices.Count == 0)
            return BadRequestResponse("A paid plan needs at least one price.");

        var snapshotForCheck = await catalog.GetAsync();
        if (BelowFreeRefusal(request.FeatureKey, isDefault: false, ToRaw(request), snapshotForCheck, null) is { } refusal) return refusal;

        var code = NormalizeCode(request.Code);
        if (await unitOfWork.Plans.CodeExistsAsync(request.FeatureKey, code, null))
            return ConflictResponse("A plan with this code already exists for this feature.", "PlanCodeExists");
        var playProductId = Clean(request.PlayProductId);
        if (playProductId != null && await db.Plans.AnyAsync(p => p.PlayProductId == playProductId))
            return ConflictResponse(PlayIdExistsMessage, PlanErrorTypes.PlayIdExists);

        var now = DateTime.UtcNow;
        var plan = new Plan
        {
            Id = Guid.NewGuid(),
            FeatureKey = request.FeatureKey,
            Code = code,
            Name = request.Name.Trim(),
            Tagline = string.IsNullOrWhiteSpace(request.Tagline) ? null : request.Tagline.Trim(),
            IsDefault = false,
            IsEnabled = request.IsEnabled,
            TrialDays = request.TrialDays,
            SortOrder = request.SortOrder,
            PlayProductId = playProductId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        unitOfWork.Plans.ReplaceDetails(plan, ToFeatures(request), ToPrices(request));
        await unitOfWork.Plans.AddAsync(plan);

        catalog.Invalidate();
        try
        {
            await unitOfWork.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            await catalog.RefreshAsync();
            return IsPlayIdConflict(ex)
                ? ConflictResponse(PlayIdExistsMessage, PlanErrorTypes.PlayIdExists)
                : ConflictResponse("A plan with this code already exists for this feature.", "PlanCodeExists");
        }
        await catalog.RefreshAsync();

        return CreatedResponse(ToDto(plan, await PlayPricesAsync(db)), $"/api/v1/admin/plans/{plan.Id}");
    }

    // The default (free) plan keeps IsDefault, stays enabled and has no prices. Holders of an edited plan
    // get their listing ranks re-applied in one set-based pass.
    public static async Task<IResult> UpdatePlan(
        Guid id, UpsertPlanRequest request, IValidator<UpsertPlanRequest> validator,
        IUnitOfWork unitOfWork, IPlanCatalogCache catalog,
        ILiveSlotService slots, IListingCacheInvalidator invalidator, ILoggerFactory loggerFactory, ApplicationDbContext db,
        [Microsoft.AspNetCore.Mvc.FromServices] IOutingLockReconcile? seekerPlans = null,
        [Microsoft.AspNetCore.Mvc.FromServices] IPlanReconcileSignal? reconcileSignal = null)
    {
        var logger = loggerFactory.CreateLogger(nameof(AdminPlanHandlers));
        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var plan = await unitOfWork.Plans.GetWithDetailsAsync(id);
        if (plan == null) return NotFoundResponse("Plan not found");
        if (plan.FeatureKey != request.FeatureKey)
            return BadRequestResponse("The feature of a plan cannot be changed.");

        if (plan.IsDefault)
        {
            if (!request.IsEnabled) return BadRequestResponse("The default plan cannot be disabled.");
            if (request.Prices is { Count: > 0 }) return BadRequestResponse("The default plan cannot have prices.");
            if (request.TrialDays > 0) return BadRequestResponse("The default plan cannot have a trial.");
            if (!string.IsNullOrWhiteSpace(request.PlayProductId))
                return BadRequestResponse("The default plan cannot have a Play product id.");
        }
        else if (request.Prices == null || request.Prices.Count == 0)
        {
            return BadRequestResponse("A paid plan needs at least one price.");
        }

        // A key the request leaves out keeps its stored value (section 9 A1); Plus never below Free for a limit key, both directions.
        var merged = PlanValueRules.Merge(plan.Features.ToDictionary(f => f.Key, f => f.Value),
            (request.Features ?? []).Select(f => (f.Key, f.Value)));
        if (BelowFreeRefusal(plan.FeatureKey, plan.IsDefault, merged, await catalog.GetAsync(), plan.Id) is { } refusal)
            return refusal;

        var code = NormalizeCode(request.Code);
        if (await unitOfWork.Plans.CodeExistsAsync(plan.FeatureKey, code, plan.Id))
            return ConflictResponse("A plan with this code already exists for this feature.", "PlanCodeExists");
        var playProductId = Clean(request.PlayProductId);
        if (playProductId != null && await db.Plans.AnyAsync(p => p.PlayProductId == playProductId && p.Id != plan.Id))
            return ConflictResponse(PlayIdExistsMessage, PlanErrorTypes.PlayIdExists);

        plan.Code = code;
        plan.Name = request.Name.Trim();
        plan.Tagline = string.IsNullOrWhiteSpace(request.Tagline) ? null : request.Tagline.Trim();
        plan.IsEnabled = request.IsEnabled;
        plan.TrialDays = request.TrialDays;
        plan.SortOrder = request.SortOrder;
        plan.PlayProductId = playProductId;
        plan.UpdatedAt = DateTime.UtcNow;
        unitOfWork.Plans.ReplaceDetails(plan, merged.Select(kv => new PlanFeature { Id = Guid.NewGuid(), Key = kv.Key, Value = kv.Value }), ToPrices(request));

        catalog.Invalidate();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            await unitOfWork.SaveChangesAsync();
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateException ex)
        {
            await unitOfWork.RollbackTransactionAsync();
            await catalog.RefreshAsync();
            return IsPlayIdConflict(ex)
                ? ConflictResponse(PlayIdExistsMessage, PlanErrorTypes.PlayIdExists)
                : ConflictResponse("A plan with this code already exists for this feature.", "PlanCodeExists");
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            await catalog.RefreshAsync();
            throw;
        }
        await catalog.RefreshAsync();
        // Seeker plans rank no listings: the owners whose plans and events the new values move are reconciled in batches by the
        // plan lifecycle worker (woken now), so the save never waits for every owner. Without the worker's signal it runs here.
        if (plan.FeatureKey == PlanFeatures.Seeker)
        {
            if (reconcileSignal is not null and not NullPlanReconcileSignal)
            {
                reconcileSignal.Request();
                logger.LogInformation("Seeker plan {PlanId} edit: lock reconcile requested", plan.Id);
            }
            else if (seekerPlans != null)
            {
                try
                {
                    await seekerPlans.ReconcileAllAsync();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Seeker reconcile after plan {PlanId} edit failed; the sweep will repair it", plan.Id);
                }
            }
            return OkResponse(ToDto(plan, await PlayPricesAsync(db)));
        }

        try
        {
            var fixedRanks = await slots.ReconcileRanksAsync(plan.FeatureKey);
            if (fixedRanks.Rows > 0)
            {
                logger.LogInformation("Plan {PlanId} edit re-ranked {Rows} {Kind} listings", plan.Id, fixedRanks.Rows, plan.FeatureKey);
                await invalidator.BustDistrictsAsync(plan.FeatureKey, fixedRanks.DistrictIds);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Rank re-apply after plan {PlanId} edit failed; the daily reconcile will repair it", plan.Id);
        }

        return OkResponse(ToDto(plan, await PlayPricesAsync(db)));
    }

    private static Dictionary<string, int> ToRaw(UpsertPlanRequest request)
        => (request.Features ?? []).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    // 400 PlanValueBelowFree { key, free, plus } when a limit key of a paid plan would sit below the default (Free) plan.
    private static IResult? BelowFreeRefusal(string featureKey, bool isDefault, IReadOnlyDictionary<string, int> raw, PlanCatalogSnapshot snapshot, Guid? planId)
    {
        if (featureKey == PlanFeatures.Seeker) return SeekerBelowFreeRefusal(isDefault, raw, snapshot, planId);
        var values = PlanFeatureValues.From(raw);
        if (isDefault)
        {
            foreach (var other in snapshot.PlansOf(featureKey).Where(p => !p.IsDefault && p.Id != planId))
                if (PlanValueRules.BelowFree(featureKey, values, other.Values) is { } hit) return Refusal(hit);
            return null;
        }
        return PlanValueRules.BelowFree(featureKey, snapshot.DefaultValues(featureKey), values) is { } below ? Refusal(below) : null;
    }

    // Seeker plans: the same rule on the seven Seeker keys, from the raw catalog features (SeekerPlanValueRules).
    private static IResult? SeekerBelowFreeRefusal(bool isDefault, IReadOnlyDictionary<string, int> raw, PlanCatalogSnapshot snapshot, Guid? planId)
    {
        var plans = snapshot.PlansOf(PlanFeatures.Seeker);
        if (isDefault)
        {
            foreach (var other in plans.Where(p => !p.IsDefault && p.Id != planId))
                if (SeekerPlanValueRules.BelowFree(raw, other.Features) is { } hit) return Refusal(hit);
            return null;
        }
        var free = plans.FirstOrDefault(p => p.IsDefault)?.Features ?? new Dictionary<string, int>();
        return SeekerPlanValueRules.BelowFree(free, raw) is { } below ? Refusal(below) : null;
    }

    private static IResult Refusal(PlanValueBelowFree hit)
        => ErrorResponse(OwnerErrorTypes.StatusOf(OwnerErrorTypes.PlanValueBelowFree), OwnerErrorTypes.MessageOf(OwnerErrorTypes.PlanValueBelowFree),
            OwnerErrorTypes.PlanValueBelowFree, new { key = hit.Key, free = hit.Free, plus = hit.Plus });

    private const string PlayIdExistsMessage = "This Google Play product or base plan id is already used by another plan.";

    private sealed class PlayPriceRow
    {
        public string ProductId { get; set; } = string.Empty;
        public string BasePlanId { get; set; } = string.Empty;
        public long RecurringPriceMicros { get; set; }
    }

    private static string NormalizeCode(string code) => code.Trim().ToUpperInvariant();

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsPlayIdConflict(DbUpdateException ex)
        => (ex.InnerException as PostgresException)?.ConstraintName is "ix_plans_play_product" or "ix_planprices_play_baseplan";

    // Google's current INR price in paise per (product, base plan), from the most recently synced subscription.
    private static async Task<Dictionary<(string ProductId, string BasePlanId), long>> PlayPricesAsync(ApplicationDbContext db)
    {
        var rows = await db.Database.SqlQueryRaw<PlayPriceRow>("""
            SELECT DISTINCT ON ("ProductId", "BasePlanId") "ProductId", "BasePlanId", "RecurringPriceMicros"
            FROM "PlaySubscriptions"
            WHERE "BasePlanId" IS NOT NULL AND "RecurringPriceMicros" IS NOT NULL AND "RecurringPriceCurrency" = 'INR'
            ORDER BY "ProductId", "BasePlanId", "LastSyncedAt" DESC NULLS LAST
            """).ToListAsync();
        return rows.ToDictionary(
            r => (r.ProductId, r.BasePlanId),
            r => Money.PaiseFromMicros(r.RecurringPriceMicros));
    }

    private static long? PlayPaiseOf(Plan p, PlanPrice x, IReadOnlyDictionary<(string ProductId, string BasePlanId), long> playPrices)
        => p.PlayProductId != null && x.PlayBasePlanId != null && playPrices.TryGetValue((p.PlayProductId, x.PlayBasePlanId), out var paise)
            ? paise
            : null;

    private static IEnumerable<PlanFeature> ToFeatures(UpsertPlanRequest request)
        => (request.Features ?? []).Select(f => new PlanFeature { Id = Guid.NewGuid(), Key = f.Key, Value = f.Value });

    private static IEnumerable<PlanPrice> ToPrices(UpsertPlanRequest request)
        => (request.Prices ?? []).Select(p => new PlanPrice
        {
            Id = Guid.NewGuid(),
            CycleMonths = (short)p.CycleMonths,
            PriceInr = p.PriceInr,
            RazorpayPlanId = string.IsNullOrWhiteSpace(p.RazorpayPlanId) ? null : p.RazorpayPlanId.Trim(),
            PlayBasePlanId = Clean(p.PlayBasePlanId),
            PlayTrialOfferId = Clean(p.PlayTrialOfferId),
            IsEnabled = p.IsEnabled,
        });

    internal static AdminPlanDto ToDto(Plan p, IReadOnlyDictionary<(string ProductId, string BasePlanId), long> playPrices) => new()
    {
        Id = p.Id,
        FeatureKey = p.FeatureKey,
        Code = p.Code,
        Name = p.Name,
        Tagline = p.Tagline,
        IsDefault = p.IsDefault,
        IsEnabled = p.IsEnabled,
        TrialDays = p.TrialDays,
        SortOrder = p.SortOrder,
        PlayProductId = p.PlayProductId,
        Features = p.Features.OrderBy(f => Array.IndexOf(PlanFeatureKeys.All, f.Key))
            .Select(f => new AdminPlanFeatureDto { Key = f.Key, Value = f.Value }).ToList(),
        Prices = p.Prices.OrderBy(x => x.CycleMonths)
            .Select(x => new AdminPlanPriceDto
            {
                Id = x.Id,
                CycleMonths = x.CycleMonths,
                PriceInr = x.PriceInr,
                RazorpayPlanId = x.RazorpayPlanId,
                IsEnabled = x.IsEnabled,
                PlayBasePlanId = x.PlayBasePlanId,
                PlayTrialOfferId = x.PlayTrialOfferId,
                PlayRecurringPriceInr = PlayPaiseOf(p, x, playPrices) is { } paise ? Money.RupeesFromPaise(paise) : null,
                PlayRecurringPricePaise = PlayPaiseOf(p, x, playPrices),
                PlayPriceMismatch = PlayPaiseOf(p, x, playPrices) is { } play && play != Money.PaiseFromRupees(x.PriceInr),
            }).ToList(),
        LowPriceWarning = p.Prices.Any(x => x.PriceInr < PlanRules.LowPriceWarningInr),
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
    };
}
