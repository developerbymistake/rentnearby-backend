using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Owner.Be3;

// Owner decision 4 (2026-12-02): Vehicle access and Host lives here are dropped from the stay everywhere.
public class StayDroppedFieldsTests
{
    private static readonly string[] Dropped = ["VehicleAccess", "HostLivesHere"];

    [Theory]
    [InlineData(typeof(UpsertStayBasicRequest))]
    [InlineData(typeof(StayListing))]
    [InlineData(typeof(StayPublicDto))]
    [InlineData(typeof(StayPublicSlugDto))]
    [InlineData(typeof(StayOwnerDto))]
    [InlineData(typeof(AdminStayDto))]
    public void Type_has_no_vehicle_access_or_host_lives_here(Type type)
    {
        var names = type.GetProperties().Select(p => p.Name).ToHashSet();
        foreach (var field in Dropped) Assert.DoesNotContain(field, names);
    }

    [Fact]
    public void Basic_details_without_the_dropped_fields_pass_validation()
    {
        var result = new UpsertStayBasicRequestValidator().Validate(Requests.UpsertStayBasic());
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
    }

    [Theory]
    [InlineData("RentNearBy.Api", "Validators", "UpsertStayBasicRequestValidator.cs")]
    [InlineData("RentNearBy.Api", "Handlers", "StayHandlers.cs")]
    [InlineData("RentNearBy.Core", "Models", "StayOptions.cs")]
    [InlineData("RentNearBy.Infrastructure", "Data", "ApplicationDbContext.cs")]
    [InlineData("RentNearBy.Infrastructure", "Data", "DemoSeed", "NainitalDemoSeeder.cs")]
    public void Source_never_names_the_dropped_fields(params string[] path)
    {
        var src = Be3Kit.Source(path);
        foreach (var field in Dropped) Assert.DoesNotContain(field, src);
        Assert.DoesNotContain("StayVehicleAccess", src);
    }
}
