using System.Text.RegularExpressions;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Regression;

// One month plan only (owner 2026-12-02): Stay Plus 500, Taxi Plus 300, Bakhli Plus 200, no free trial for any role.
// The seeder must carry these values, no trial and no 3 or 12 month row.
public class NoTrialSeedGuardTests
{
    private static string Seeder()
        => File.ReadAllText(Path.Combine(RepoRoot(), "RentNearBy.Infrastructure", "Data", "DataSeeder.cs"));

    [Fact]
    public void Owner_plus_prices_are_the_play_console_prices()
    {
        var source = Seeder();
        Assert.Contains("ListingKinds.Stay => 500,", source);
        Assert.Contains("ListingKinds.Taxi => 300,", source);
    }

    [Fact]
    public void Seeker_plus_prices_are_the_play_console_prices()
    {
        Assert.Equal(200, SeekerPlanSeed.Price1m);
    }

    [Fact]
    public void No_plan_is_seeded_with_a_trial()
    {
        var source = Seeder();
        Assert.DoesNotMatch(@"TrialDays\s*=\s*[1-9]", source);
        Assert.DoesNotMatch(@"PlayTrialOfferId\s*=\s*""", source);
        Assert.Contains("SyncSeedNoTrialAsync(db)", source);
        Assert.DoesNotContain("trial-7d", source);
    }

    [Fact]
    public void Old_seed_prices_move_to_the_new_prices_on_an_existing_database()
    {
        var source = Seeder();
        foreach (var row in new[] { "(3, 1, 399, 500)", "(3, 1, 400, 500)", "(4, 1, 149, 300)", "(4, 1, 150, 300)" })
            Assert.Contains(row, source);
    }

    [Fact]
    public void Only_one_month_price_rows_are_synced()
    {
        var rows = Regex.Matches(Seeder(), @"\(\s*(\d+)\s*,\s*(\d+)\s*,\s*\d+\s*,\s*\d+\s*\)");
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal("1", r.Groups[2].Value));
        Assert.DoesNotMatch(@"CycleMonths\s*=\s*(3|12)\b", Seeder());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }
}
