using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Limits;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Plans;

// GET /plans/me for a Seeker (04 section 6.1, row 60): the same state rule as the plan card of the owner roles, for every
// state the server can be in, and it always equals /social/me.limits.planState. Needs RENTNEARBY_TEST_DB (PostGIS);
// WRITTEN, NOT RUN on the build machine.
public class SeekerMyPlanStateTests(TestDatabase db) : OutingLimitsDbBase(db)
{
    private async Task<MyPlanDto> MyPlanAsync(Guid user, bool paymentOn = true)
    {
        await using var ctx = CreateContext();
        var catalog = new FixedPlanCatalog(Catalog());
        var payment = new FixedPaymentFeature(paymentOn ? PaymentFeatureStates.On() : PaymentFeatureStates.Off());
        var uow = new UnitOfWork(ctx);
        var service = new PlanPurchaseService(ctx, uow, null!, catalog, payment, new PlanEntitlementService(ctx, catalog, payment), null!, null!,
            null!, null!, null!, uow.PlaySubscriptions, Options.Create(new PlayBillingOptions { PackageName = "in.bakhli.test" }),
            NullLogger<PlanPurchaseService>.Instance);
        return await service.GetMyPlanAsync(user);
    }

    private async Task AssertStateAsync(Guid user, string state, bool paymentOn = true)
    {
        var dto = await MyPlanAsync(user, paymentOn);
        Assert.Equal(PlanFeatures.Seeker, dto.FeatureKey);
        Assert.Equal(state, dto.State);
        Assert.Equal(state, (await LimitsAsync(user, paymentOn)).PlanState);
        Assert.False(dto.TrialAvailable);
    }

    [IntegrationFact]
    public async Task Free()
    {
        var me = await SeekerAsync();
        await AssertStateAsync(me, OwnerPlanCardStates.Free);
        var dto = await MyPlanAsync(me);
        Assert.False(dto.IsPaid);
        Assert.Null(dto.Play);
    }

    [IntegrationTheory]
    [InlineData(PlayStates.Active, true, OwnerPlanCardStates.Plus)]
    [InlineData(PlayStates.Canceled, false, OwnerPlanCardStates.Cancelled)]
    [InlineData(PlayStates.InGracePeriod, true, OwnerPlanCardStates.Grace)]
    public async Task Play_owned_states(string playState, bool autoRenew, string state)
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, playState);
        await using (var ctx = CreateContext())
            await ctx.PlaySubscriptions.Where(s => s.Id == sub).ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoRenewEnabled, autoRenew));
        await BuyPlusAsync(me, playSubscriptionId: sub, playState: playState, autoRenew: autoRenew);
        await AssertStateAsync(me, state);
        var dto = await MyPlanAsync(me);
        Assert.True(dto.IsPaid);
        Assert.Equal(playState, dto.Play!.State);
        Assert.True(dto.Play.OwnsActivePlan);
    }

    [IntegrationFact]
    public async Task Trial_row()
    {
        var me = await SeekerAsync();
        await BuyPlusAsync(me, UserPlanSources.Trial);
        await AssertStateAsync(me, OwnerPlanCardStates.Trial);
    }

    [IntegrationFact]
    public async Task Admin_grant_with_payment_on_and_off()
    {
        var me = await SeekerAsync();
        await BuyPlusAsync(me, UserPlanSources.AdminGrant);
        await AssertStateAsync(me, OwnerPlanCardStates.AdminGrant);
        await AssertStateAsync(me, OwnerPlanCardStates.AdminGrant, paymentOn: false);
    }

    [IntegrationTheory]
    [InlineData(PlayStates.OnHold)]
    [InlineData(PlayStates.Paused)]
    public async Task On_hold_and_paused(string playState)
    {
        var me = await SeekerAsync();
        var sub = await PlaySubscriptionAsync(me, playState);
        var row = await BuyPlusAsync(me, playSubscriptionId: sub, playState: PlayStates.Active);
        await SetPlanAsync(row, UserPlanStatuses.Expired, playState: playState);
        await AssertStateAsync(me, OwnerPlanCardStates.OnHold);
        Assert.Equal(playState, (await MyPlanAsync(me)).Play!.State);
    }

    [IntegrationFact]
    public async Task Ended_then_free_after_the_window()
    {
        var me = await SeekerAsync();
        var row = await BuyPlusAsync(me);
        await SetPlanAsync(row, UserPlanStatuses.Expired, endsInDays: -1);
        await AssertStateAsync(me, OwnerPlanCardStates.Ended);
        await SetPlanAsync(row, UserPlanStatuses.Expired, endsInDays: -45);
        await AssertStateAsync(me, OwnerPlanCardStates.Free);
    }

    [IntegrationFact]
    public async Task Payment_off()
    {
        var me = await SeekerAsync();
        await AssertStateAsync(me, OwnerPlanCardStates.PaymentOff, paymentOn: false);
    }

    // The listing blocks stay empty for a Seeker; his numbers are on /social/me.
    [IntegrationFact]
    public async Task Listing_blocks_stay_empty()
    {
        var me = await SeekerAsync();
        var dto = await MyPlanAsync(me);
        Assert.Equal(0, dto.PausedByPlanCount);
        Assert.Null(dto.PaymentStartsOn);
        Assert.False(dto.PlansStartedToday);
    }

    [Fact]
    public void My_plan_fills_state_and_trial_for_a_seeker()
    {
        var source = OutingModel.Sources("RentNearBy.Infrastructure", "Services").Single(f => f.Path.EndsWith("PlanPurchaseService.cs", StringComparison.Ordinal)).Text;
        var method = source.IndexOf("public async Task<MyPlanDto> GetMyPlanAsync", StringComparison.Ordinal);
        var seeker = source.IndexOf("if (feature == PlanFeatures.Seeker)", method, StringComparison.Ordinal);
        var returns = source.IndexOf("return dto;", seeker, StringComparison.Ordinal);
        var block = source[seeker..returns];
        Assert.Contains("dto.State = ", block);
        Assert.Contains("dto.TrialAvailable = ", block);
    }
}
