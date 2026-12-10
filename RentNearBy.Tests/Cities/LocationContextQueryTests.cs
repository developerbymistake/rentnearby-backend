using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Cities;

public class LocationContextQueryTests
{
    [Fact]
    public void AddressDistrictQuery_DoesNotRepeatTheBoundaryPerCity()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);

        // Split query: the first statement is the district alone, cities come in their own statement.
        var sql = LocationsHandlers.AddressDistrictQuery(db, Guid.NewGuid()).ToQueryString();

        Assert.Contains("\"Boundary\"", sql);
        Assert.DoesNotContain("\"Cities\"", sql);
        Assert.Contains("split-query", sql);
    }
}
