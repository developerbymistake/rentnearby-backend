using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Core;

// Pure rules of the create path: plan dates, the brakes on a public outing.
public class OutingCreateRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = IstTime.TodayIst(Now);

    private static WhenRequest Exact(int startIn, int nights) => new()
    {
        Mode = OutingDateModes.WireExact, StartDate = Today.AddDays(startIn), EndDate = Today.AddDays(startIn + nights),
    };

    [Fact]
    public void Exact_dates_today_to_365_days_and_up_to_5_nights()
    {
        var ok = OutingService.DatesOf(Exact(0, 5), Now);
        Assert.Null(ok.Error);
        Assert.Equal(OutingDateModes.Exact, ok.Value.Mode);
        Assert.Equal(OutingClock.EndsAtExact(Today.AddDays(5)), ok.Value.EndsAt);
        Assert.Null(OutingService.DatesOf(Exact(OutingLimits.ExactStartAheadDays, 0), Now).Error);
    }

    [Fact]
    public void Exact_dates_refusals()
    {
        Assert.Equal(SocialErrorTypes.TripTooLong, OutingService.DatesOf(Exact(1, 6), Now).Error!.Value.Type);
        Assert.Equal(SocialErrorTypes.TripDatesInvalid, OutingService.DatesOf(Exact(-1, 1), Now).Error!.Value.Type);
        Assert.Equal(SocialErrorTypes.TripDatesInvalid, OutingService.DatesOf(Exact(OutingLimits.ExactStartAheadDays + 1, 0), Now).Error!.Value.Type);
        Assert.Equal(SocialErrorTypes.TripDatesInvalid, OutingService.DatesOf(new WhenRequest
        {
            Mode = OutingDateModes.WireExact, StartDate = Today.AddDays(3), EndDate = Today.AddDays(2),
        }, Now).Error!.Value.Type);
        Assert.Equal(SocialErrorTypes.InvalidPlan, OutingService.DatesOf(new WhenRequest { Mode = OutingDateModes.WireExact }, Now).Error!.Value.Type);
        Assert.Equal(SocialErrorTypes.InvalidPlan, OutingService.DatesOf(new WhenRequest
        {
            Mode = OutingDateModes.WireExact, StartDate = Today, EndDate = Today, Months = 2,
        }, Now).Error!.Value.Type);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    public void Rough_window_1_to_6_months_from_today(int months)
    {
        var r = OutingService.DatesOf(new WhenRequest { Mode = OutingDateModes.WireRough, Months = months }, Now);
        Assert.Null(r.Error);
        Assert.Equal(OutingClock.WindowUntil(Today, months), r.Value.Until);
        Assert.Null(r.Value.Start);
        Assert.Equal((short)months, r.Value.Months);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Rough_window_out_of_range_is_invalid(int months)
        => Assert.Equal(SocialErrorTypes.InvalidPlan,
            OutingService.DatesOf(new WhenRequest { Mode = OutingDateModes.WireRough, Months = months }, Now).Error!.Value.Type);

    [Fact]
    public void Missing_or_unknown_when_is_invalid()
    {
        Assert.NotNull(OutingService.DatesOf(null, Now).Error);
        Assert.NotNull(OutingService.DatesOf(new WhenRequest { Mode = "soon" }, Now).Error);
    }

    private static OutingCreatorHead Head(TimeSpan age, int plans = 0, int events = 0, bool returning = false, DateTime? held = null) => new()
    {
        AccountCreatedAt = Now - age, HasProfile = true, Gender = SocialGenders.Male, PublicPlans = plans, PublicEvents = events,
        Returning = returning, HeldUntil = held,
    };

    [Theory]
    [InlineData(OutingKinds.Plan)]
    [InlineData(OutingKinds.Event)]
    public void New_account_may_create_one_public_outing_of_each_kind_in_its_first_24_hours(string kind)
    {
        var plan = kind == OutingKinds.Plan;
        var other = plan ? OutingKinds.Event : OutingKinds.Plan;
        var used = Head(TimeSpan.FromHours(2), plans: plan ? 1 : 0, events: plan ? 0 : 1);

        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(2)), kind, Now));
        Assert.Equal(Now - TimeSpan.FromHours(2) + OutingLimits.NewAccountFor, OutingService.PublicBrake(used, kind, Now));
        Assert.Null(OutingService.PublicBrake(used, other, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(25), plans: 3, events: 3), kind, Now));
    }

    [Theory]
    [InlineData(OutingKinds.Plan)]
    [InlineData(OutingKinds.Event)]
    public void Returning_account_creates_no_public_outing_for_48_hours(string kind)
    {
        Assert.NotNull(OutingService.PublicBrake(Head(TimeSpan.FromHours(30), returning: true), kind, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(49), returning: true), kind, Now));
    }

    [Theory]
    [InlineData(OutingKinds.Plan)]
    [InlineData(OutingKinds.Event)]
    public void A_held_account_creates_no_public_outing_until_the_hold_ends(string kind)
    {
        Assert.Equal(Now.AddHours(5), OutingService.PublicBrake(Head(TimeSpan.FromDays(40), held: Now.AddHours(5)), kind, Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromDays(40), held: Now.AddHours(-1)), kind, Now));
    }
}
