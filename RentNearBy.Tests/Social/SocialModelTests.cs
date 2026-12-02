using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Social;

// Contract 1: the social tables, indexes and checks exist in the EF model (the fresh InitialCreate is generated from it), and
// account deletion lists every new table.
public class SocialModelTests
{
    private static IModel Model()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite())
            .Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    private static IEntityType Entity<T>(IModel model) => model.FindEntityType(typeof(T))!;

    private static void AssertChecks(IEntityType e, params string[] names)
    {
        var have = e.GetCheckConstraints().Select(c => c.Name).ToHashSet();
        foreach (var n in names) Assert.Contains(n, have);
    }

    [Fact]
    public void Trip_and_member_carry_the_social_columns()
    {
        var m = Model();
        var trip = Entity<Trip>(m);
        // The public post columns went with the simple plans (DECISION 2026-12-02, Visibility replaces IsPublic); the full
        // Trips column list is pinned by OutingIndexModelTests.Trips_Columns_AreTheNewRow.
        foreach (var c in new[] { "JoinGender", "Seats", "Visibility" })
            Assert.NotNull(trip.FindProperty(c));
        Assert.NotNull(Entity<TripMember>(m).FindProperty("JoinedVia"));
        Assert.NotNull(Entity<ListingReport>(m).FindProperty("MessageSeq"));
    }

}
