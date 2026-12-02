using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social;

// Owner decision 3 (2026-12-02): the 07:00 nearby digest goes only to travellers whose SeekerNearMe switch is on, by the same
// rule as SeekerLimitsService.Compute: payment off = everyone (max over enabled plans), payment on = Free value, or an entitled
// Seeker row of a plan that has the switch.
public class NearbyDigestNearMeTests
{
    private static readonly Guid Plus2Id = Guid.Parse("5e5e5e5e-0000-0000-0000-000000000002");

    private static CatalogPlan Plan(Guid id, bool isDefault, Func<string, int> value, bool enabled = true)
    {
        var features = SeekerPlanKeys.All.ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode, isDefault ? "Free" : SeekerPlanSeed.PlusName,
            null, isDefault, enabled, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features), Array.Empty<CatalogPrice>(),
            isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    private static readonly CatalogPlan Free = Plan(SeekerPlanSeed.FreePlanId, true, SeekerPlanKeys.FreeDefault);
    private static readonly CatalogPlan Plus = Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault);

    [Fact]
    public void Payment_off_keeps_the_digest_for_everyone()
    {
        var (all, plans) = NearbyDigestJob.NearMeAudience([Free, Plus], paymentOn: false);
        Assert.True(all);
        Assert.Empty(plans);
    }

    [Fact]
    public void Payment_on_free_user_is_left_out_and_only_plus_rows_qualify()
    {
        var (all, plans) = NearbyDigestJob.NearMeAudience([Free, Plus], paymentOn: true);
        Assert.False(all);
        Assert.Equal(new[] { SeekerPlanSeed.PlusPlanId }, plans);
    }

    [Fact]
    public void Payment_on_with_the_switch_on_the_free_plan_reaches_everyone()
    {
        var free = Plan(SeekerPlanSeed.FreePlanId, true, k => k == SeekerPlanKeys.NearMe ? 1 : SeekerPlanKeys.FreeDefault(k));
        Assert.True(NearbyDigestJob.NearMeAudience([free, Plus], paymentOn: true).All);
    }

    [Fact]
    public void A_paid_plan_without_the_switch_does_not_qualify_and_a_disabled_plan_keeps_its_subscribers()
    {
        var noNear = Plan(Plus2Id, false, k => k == SeekerPlanKeys.NearMe ? 0 : SeekerPlanKeys.PlusDefault(k));
        var disabledPlus = Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault, enabled: false);
        var (all, plans) = NearbyDigestJob.NearMeAudience([Free, disabledPlus, noNear], paymentOn: true);
        Assert.False(all);
        Assert.Equal(new[] { SeekerPlanSeed.PlusPlanId }, plans);
    }

    [Fact]
    public void Payment_off_with_no_plan_holding_the_switch_sends_to_nobody()
    {
        var plusOff = Plan(SeekerPlanSeed.PlusPlanId, false, k => k == SeekerPlanKeys.NearMe ? 0 : SeekerPlanKeys.PlusDefault(k));
        var (all, plans) = NearbyDigestJob.NearMeAudience([Free, plusOff], paymentOn: false);
        Assert.False(all);
        Assert.Empty(plans);
    }

    [Fact]
    public void The_digest_statement_applies_the_switch_to_every_candidate()
    {
        var sql = NearbyDigestJob.DigestSql;
        Assert.Contains(NearbyDigestJob.NearMeSql("pr"), sql);
        Assert.Contains("@nearAll OR EXISTS", sql);
        Assert.Contains("upl.\"PlanId\" = ANY(@nearPlans)", sql);
        Assert.Contains($"upl.\"FeatureKey\" = '{PlanFeatures.Seeker}'", sql);
        Assert.Contains(RentNearBy.Infrastructure.Services.PlanRowSql.EntitledSql("upl"), sql);
    }

    [Fact]
    public void The_admin_label_names_the_benefit()
        => Assert.Equal("People Near You", SeekerPlanValueRules.Label(SeekerPlanKeys.NearMe));
}
