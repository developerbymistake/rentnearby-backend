using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Limits;

// Shared database helpers of the limit and lock tests. Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN on the build
// machine. The plan state of a seeker is REAL rows (UserPlans, PlaySubscriptions): the limits come from the real
// SeekerLimitsService over the real head read, the locks from the real OutingLockReconcile. The plan pipeline is stood in for
// by its own hook: a transaction, the owner's Users row lock, PlanSlotService grant / expiry effects, commit.
public abstract class OutingLimitsDbBase(TestDatabase db) : IntegrationTestBase(db)
{
    protected const string P = OutingKinds.Plan;
    protected const string E = OutingKinds.Event;

    protected sealed record Kit(
        ApplicationDbContext Ctx, SeekerLimitsService Limits, OutingLimitFacts Facts, OutingLimitGuard Guard,
        OutingLockReconcile Reconcile, PlanSlotService Slots, RecordingLiveHints Hints);

    protected sealed record TripState(Guid Id, string Kind, DateTime CreatedAt, bool Locked, string JoinGender);

    protected static CatalogPlan SeekerPlan(bool plus, Dictionary<string, int>? overrides = null, bool enabled = true)
    {
        var features = SeekerPlanKeys.All.ToDictionary(k => k, k => plus ? SeekerPlanKeys.PlusDefault(k) : SeekerPlanKeys.FreeDefault(k));
        foreach (var (k, v) in overrides ?? []) features[k] = v;
        return new CatalogPlan(plus ? SeekerPlanSeed.PlusPlanId : SeekerPlanSeed.FreePlanId, PlanFeatures.Seeker,
            plus ? SeekerPlanSeed.PlusCode : SeekerPlanSeed.FreeCode, plus ? SeekerPlanSeed.PlusName : "Free", null, !plus, enabled, 0, plus ? 1 : 0,
            features, PlanFeatureValues.From(features), [], plus ? SeekerPlanSeed.PlayProductId : null);
    }

    protected static PlanCatalogSnapshot Catalog(Dictionary<string, int>? free = null, Dictionary<string, int>? plus = null)
        => new([SeekerPlan(false, free), SeekerPlan(true, plus)]);

    protected static Kit Build(ApplicationDbContext ctx, bool paymentOn = true, PlanCatalogSnapshot? catalog = null)
    {
        var plans = new FixedPlanCatalog(catalog ?? Catalog());
        var payment = new FixedPaymentFeature(paymentOn ? PaymentFeatureStates.On() : PaymentFeatureStates.Off());
        var inputs = new SeekerPlanInputs(plans, payment);
        var facts = new OutingLimitFacts(ctx, inputs, TimeProvider.System);
        var limits = new SeekerLimitsService(facts, inputs);
        var hints = new RecordingLiveHints();
        var reconcile = new OutingLockReconcile(ctx, limits, hints, new NoticeWriter(ctx), NullLogger<OutingLockReconcile>.Instance);
        var slots = new PlanSlotService(ctx, null!, plans, payment, null!, reconcile);
        return new Kit(ctx, limits, facts, new OutingLimitGuard(ctx, limits), reconcile, slots, hints);
    }

    protected async Task<Guid> SeekerAsync(string gender = SocialGenders.Female)
    {
        await using var ctx = CreateContext();
        // UserPlans and PlaySubscriptions point at the seeded Seeker plans.
        await DataSeeder.SeedSeekerPlansAsync(ctx);
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, gender);
        return id;
    }

    // n outings of one kind, oldest first, one minute apart, all older than "now" so later creates are the newest.
    protected async Task<List<Guid>> SeedAsync(Guid owner, string kind, int n, string joinGender = JoinGenders.Anyone, int ageMinutes = 600)
    {
        await using var ctx = CreateContext();
        var start = DateTime.UtcNow.AddMinutes(-ageMinutes);
        var ids = new List<Guid>();
        for (var i = 0; i < n; i++)
        {
            var id = kind == E
                ? await OutingSeed.EventAsync(ctx, owner, joinGender: joinGender)
                : await OutingSeed.PlanAsync(ctx, owner, joinGender: joinGender);
            var at = start.AddMinutes(i);
            await ctx.Trips.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CreatedAt, at));
            ids.Add(id);
        }
        return ids;
    }

    protected async Task<List<TripState>> StateAsync(Guid owner)
    {
        await using var ctx = CreateContext();
        return await ctx.Trips.AsNoTracking().Where(t => t.OwnerUserId == owner && t.State == OutingStates.Active)
            .OrderBy(t => t.CreatedAt)
            .Select(t => new TripState(t.Id, t.Kind, t.CreatedAt, t.LockedAt != null, t.JoinGender))
            .ToListAsync();
    }

    protected async Task<(int Open, int Locked)> CountAsync(Guid owner, string kind)
    {
        var rows = (await StateAsync(owner)).Where(r => r.Kind == kind).ToList();
        return (rows.Count(r => !r.Locked), rows.Count(r => r.Locked));
    }

    // ------------------------------------------------------------------------------------------------ plan rows

    protected async Task<Guid> BuyPlusAsync(Guid user, string source = UserPlanSources.Subscription, int endsInDays = 30,
        Guid? playSubscriptionId = null, string? playState = null, bool autoRenew = true)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        ctx.UserPlans.Add(new UserPlan
        {
            Id = id, UserId = user, FeatureKey = PlanFeatures.Seeker, PlanId = SeekerPlanSeed.PlusPlanId, Source = source,
            Status = UserPlanStatuses.Active, StartsAt = now.AddDays(-1), EndsAt = now.AddDays(endsInDays), CreatedAt = now, UpdatedAt = now,
            PlaySubscriptionId = playSubscriptionId, PlayState = playState, PlayAutoRenewEnabled = playSubscriptionId is null ? null : autoRenew,
        });
        await ctx.SaveChangesAsync();
        return id;
    }

    protected async Task SetPlanAsync(Guid planRowId, string status, int? endsInDays = null, string? playState = null)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        await ctx.UserPlans.Where(u => u.Id == planRowId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.Status, status)
            .SetProperty(u => u.PlayState, u => playState ?? u.PlayState)
            .SetProperty(u => u.UpdatedAt, now));
        if (endsInDays is { } days)
        {
            var ends = now.AddDays(days);
            await ctx.UserPlans.Where(u => u.Id == planRowId).ExecuteUpdateAsync(s => s.SetProperty(u => u.EndsAt, ends));
        }
    }

    protected async Task<Guid> PlaySubscriptionAsync(Guid user, string state, string mapping = PlayMappingStatuses.Mapped)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        ctx.PlaySubscriptions.Add(new PlaySubscription
        {
            Id = id, UserId = user, FeatureKey = PlanFeatures.Seeker, PlanId = SeekerPlanSeed.PlusPlanId,
            PurchaseToken = $"token-{id:N}", ProductId = SeekerPlanSeed.PlayProductId, PurchasedProductId = SeekerPlanSeed.PlayProductId,
            BasePlanId = SeekerPlanSeed.PlayBasePlanId, MappingStatus = mapping, State = state, AutoRenewEnabled = true,
            AcknowledgementState = PlayAckStates.Acknowledged, StartTime = now.AddDays(-20), ExpiryTime = now.AddDays(10),
            CreatedAt = now, UpdatedAt = now,
        });
        await ctx.SaveChangesAsync();
        return id;
    }

    protected async Task SetSubscriptionAsync(Guid subscriptionId, string state, string? mapping = null)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        await ctx.PlaySubscriptions.Where(s => s.Id == subscriptionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.State, state)
            .SetProperty(x => x.MappingStatus, x => mapping ?? x.MappingStatus)
            .SetProperty(x => x.UpdatedAt, now));
    }

    // ------------------------------------------------------------------------------------------------ pipeline hooks

    // Expiry, refund, revoke, hold start, hold end: the row was written, now its effects run under the owner lock.
    protected async Task<int> ExpireEffectsAsync(Guid user, bool paymentOn = true, PlanCatalogSnapshot? catalog = null)
    {
        await using var ctx = CreateContext();
        var kit = Build(ctx, paymentOn, catalog);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await kit.Slots.LockOwnerAsync(user);
        var result = await kit.Slots.ExpireEffectsAsync(user, PlanFeatures.Seeker);
        await tx.CommitAsync();
        await kit.Reconcile.AfterCommitAsync();
        return result.Paused;
    }

    // Grant, renew, recover, restore, reattach.
    protected async Task GrantEffectsAsync(Guid user, bool paymentOn = true, PlanCatalogSnapshot? catalog = null)
    {
        await using var ctx = CreateContext();
        var kit = Build(ctx, paymentOn, catalog);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        await kit.Slots.LockOwnerAsync(user);
        await kit.Slots.ApplyGrantEffectsAsync(user, PlanFeatures.Seeker);
        await tx.CommitAsync();
        await kit.Reconcile.AfterCommitAsync();
    }

    // The create handler's shape: transaction, the guard, the insert, commit. Null = created.
    protected async Task<OutingLimitRefusal?> CreateAsync(Guid user, string kind, string joinGender = JoinGenders.Anyone,
        bool paymentOn = true, PlanCatalogSnapshot? catalog = null)
    {
        await using var ctx = CreateContext();
        var kit = Build(ctx, paymentOn, catalog);
        await using var tx = await ctx.Database.BeginTransactionAsync();
        var refusal = await kit.Guard.RefusalUnderLockAsync(user, kind, joinGender);
        if (refusal is not null)
        {
            await tx.RollbackAsync();
            return refusal;
        }
        if (kind == E) await OutingSeed.EventAsync(ctx, user, joinGender: joinGender);
        else await OutingSeed.PlanAsync(ctx, user, joinGender: joinGender);
        await tx.CommitAsync();
        return null;
    }

    protected async Task<SeekerLimits> LimitsAsync(Guid user, bool paymentOn = true, PlanCatalogSnapshot? catalog = null)
    {
        await using var ctx = CreateContext();
        return await Build(ctx, paymentOn, catalog).Limits.GetAsync(user);
    }

    protected async Task<OwnerCounts> CountsAsync(Guid user)
    {
        await using var ctx = CreateContext();
        return await OutingLimitFacts.ReadCountsAsync(ctx, user);
    }

    protected async Task DeleteAsync(Guid tripId)
    {
        await using var ctx = CreateContext();
        await ctx.Trips.Where(t => t.Id == tripId).ExecuteDeleteAsync();
    }
}
