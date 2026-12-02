using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Core;

// Pure rules of the create path: plan dates, the brakes on a public outing, the Photon match of a typed venue.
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

    private static OutingCreatorHead Head(TimeSpan age, int publicCreated = 0, bool returning = false, DateTime? held = null) => new()
    {
        AccountCreatedAt = Now - age, HasProfile = true, Gender = SocialGenders.Male, PublicCreated = publicCreated,
        Returning = returning, HeldUntil = held,
    };

    [Fact]
    public void New_account_may_create_one_public_outing_in_its_first_24_hours()
    {
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(2)), Now));
        Assert.Equal(Now - TimeSpan.FromHours(2) + OutingLimits.NewAccountFor,
            OutingService.PublicBrake(Head(TimeSpan.FromHours(2), publicCreated: 1), Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(25), publicCreated: 3), Now));
    }

    [Fact]
    public void Returning_account_creates_no_public_outing_for_72_hours()
    {
        Assert.NotNull(OutingService.PublicBrake(Head(TimeSpan.FromHours(30), returning: true), Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromHours(73), returning: true), Now));
    }

    [Fact]
    public void A_held_account_creates_no_public_outing_until_the_hold_ends()
    {
        Assert.Equal(Now.AddHours(5), OutingService.PublicBrake(Head(TimeSpan.FromDays(40), held: Now.AddHours(5)), Now));
        Assert.Null(OutingService.PublicBrake(Head(TimeSpan.FromDays(40), held: Now.AddHours(-1)), Now));
    }

    private static PhotonPlaceVerifier.PhotonResponse Photon(string name, double lat, double lng) => new()
    {
        Features =
        [
            new PhotonPlaceVerifier.PhotonFeature
            {
                Geometry = new PhotonPlaceVerifier.PhotonGeometry { Coordinates = [lng, lat] },
                Properties = new PhotonPlaceVerifier.PhotonProperties
                {
                    Name = name, Street = "Mall Road", City = "Nainital", OsmType = "N", OsmId = 42,
                },
            },
        ],
    };

    [Fact]
    public void Photon_pick_is_verified_by_the_same_name_within_50_metres()
    {
        var ok = PhotonPlaceVerifier.Match(Photon("Tallital Boat Club", 29.3803, 79.4636), "tallital boat club", 29.3804, 79.4636);
        Assert.Equal(PhotonVerifyStatus.Verified, ok.Status);
        Assert.Equal("N42", ok.SourceId);
        Assert.Equal("Mall Road, Nainital", ok.Detail);
        Assert.Equal(PhotonVerifyStatus.NotFound,
            PhotonPlaceVerifier.Match(Photon("Tallital Boat Club", 29.3803, 79.4636), "Tallital Boat Club", 29.3853, 79.4636).Status);
        Assert.Equal(PhotonVerifyStatus.NotFound,
            PhotonPlaceVerifier.Match(Photon("Naina Devi Temple", 29.3803, 79.4636), "Tallital Boat Club", 29.3803, 79.4636).Status);
        Assert.Equal(PhotonVerifyStatus.NotFound, PhotonPlaceVerifier.Match(null, "Tallital Boat Club", 29.3803, 79.4636).Status);
    }

    [Fact]
    public void Photon_memo_key_never_holds_the_point_or_the_name()
    {
        var key = PhotonPlaceVerifier.MemoKey("Tallital Boat Club", 29.3803, 79.4636);
        Assert.StartsWith("pr:", key);
        Assert.DoesNotContain("29.38", key);
        Assert.DoesNotContain("Tallital", key, StringComparison.OrdinalIgnoreCase);
    }
}
