using Mapster;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Tests.Owner.Be3;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Stays;

// Owner issue 7: Landmark is stored on the stay, sent to the owner, admin and travellers, and kept when an old app sends nothing.
public class StayLandmarkTests
{
    public StayLandmarkTests() => MappingsOnce.Ensure();

    private static StayListing Stay() => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Address = "House 4, Mall Road",
        Landmark = "Near the bus stand",
        User = new User(),
        RegistrationTypeId = Guid.NewGuid(),
        RegistrationTypeName = "Udyam",
        RegistrationNumber = "UDYAM-UK-05-0001234",
    };

    [Fact]
    public void Every_stay_response_carries_the_landmark()
    {
        var stay = Stay();
        Assert.Equal(stay.Landmark, stay.Adapt<StayOwnerDto>().Landmark);
        Assert.Equal(stay.Landmark, stay.Adapt<StayOwnerDto>().Adapt<AdminStayDto>().Landmark);
        Assert.Equal(stay.Landmark, stay.Adapt<StayPublicDto>().Landmark);
        Assert.Equal(stay.Landmark, stay.Adapt<StayPublicSlugDto>().Landmark);
    }

    [Fact]
    public void Both_save_paths_keep_the_stored_value_when_none_is_sent_and_trim_what_is_sent()
    {
        var src = Be3Kit.Source("RentNearBy.Api", "Handlers", "StayHandlers.cs");
        const string write = "if (request.Landmark != null) stay.Landmark = request.Landmark.Trim();";
        Assert.Equal(2, src.Split(write).Length - 1);
        Assert.Equal(2, src.Split("stay.Landmark =").Length - 1);
    }
}
