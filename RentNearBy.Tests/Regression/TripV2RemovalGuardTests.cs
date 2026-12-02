using System.Reflection;
using System.Text.Json;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Tests.Regression;

// Guards from CONTRACT_V2 section 3: what trip flow v2 made dead stays gone, and the row wire shape stays as the apps read it.
public class TripV2RemovalGuardTests
{
    private static string[] Names(Type t)
        => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToArray();

    [Fact]
    public void TripOffer_has_no_needs_column_and_no_offer_shape_carries_needs()
    {
        Assert.DoesNotContain("NeedsEchoedJson", Names(typeof(TripOffer)));
        Assert.DoesNotContain("NeedsEchoed", Names(typeof(TripOfferDto)));
        Assert.DoesNotContain("NeedsEchoed", Names(typeof(SendTripOfferRequest)));
        Assert.DoesNotContain("Needs", Names(typeof(TripEnquiryContextDto)));
        Assert.DoesNotContain("Needs", Names(typeof(TripEnquiryContext)));
        Assert.Contains("Rooms", Names(typeof(TripEnquiryContextDto)));
        Assert.Contains("Rooms", Names(typeof(TripEnquiryContext)));
    }

    [Fact]
    public void Ask_again_is_gone()
    {
        Assert.Null(typeof(TripOffer).Assembly.GetType("RentNearBy.Core.DTOs.Requests.AskAgainRequest"));
        Assert.Null(typeof(TripEnquiryErrorTypes).GetField("AskAgainNothing"));
        Assert.Null(typeof(RentNearBy.Api.Handlers.TripEnquiryHandlers).GetMethod("AskAgain"));
    }


}
