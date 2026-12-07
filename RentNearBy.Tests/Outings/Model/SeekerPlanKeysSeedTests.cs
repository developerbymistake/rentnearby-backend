using System.Reflection;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// Seeker plan keys and their seed (Free / Plus), and the ONE price per paid plan.
public class SeekerPlanKeysSeedTests
{
    [Theory]
    [InlineData("SeekerPlans", 3, 6)]
    [InlineData("SeekerEvents", 3, 6)]
    [InlineData("SeekerGenderOnlyTrips", 0, 1)]
    [InlineData("SeekerFriendRequestsPerDay", 2, 10)]
    [InlineData("SeekerOpenJoinRequests", 3, 10)]
    [InlineData("SeekerNewChatsPerDay", 3, 10)]
    [InlineData("SeekerNearMe", 0, 1)]
    [InlineData("SeekerTravelMode", 0, 1)]
    [InlineData("SeekerProfileViews", 0, 1)]
    [InlineData("SeekerGroupChat", 0, 1)]
    [InlineData("SeekerPeopleSearch", 0, 1)]
    [InlineData("SeekerRides", 3, 6)]
    public void Seeds_AreFreeAndPlus(string key, int free, int plus)
    {
        Assert.Contains(key, SeekerPlanKeys.All);
        Assert.Equal(free, SeekerPlanKeys.FreeDefault(key));
        Assert.Equal(plus, SeekerPlanKeys.PlusDefault(key));
    }

    [Fact]
    public void All_HoldsExactlyTheTwelveKeys()
    {
        Assert.Equal(12, SeekerPlanKeys.All.Count);
        Assert.Equal(12, SeekerPlanKeys.All.Distinct().Count());
        Assert.Equal("SeekerRides", SeekerPlanKeys.Rides);
        Assert.Equal("SeekerPeopleSearch", SeekerPlanKeys.PeopleSearch);
        Assert.Equal("SeekerPeopleSearch", SeekerPlanKeys.All[^1]);
        Assert.Equal("SeekerPlans", SeekerPlanKeys.Plans);
        Assert.Equal("SeekerEvents", SeekerPlanKeys.Events);
        Assert.Equal("SeekerGroupChat", SeekerPlanKeys.GroupChat);
    }

    [Fact]
    public void OldKeys_AreGone()
    {
        var constants = typeof(SeekerPlanKeys).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        foreach (var removed in SeekerPlanKeys.Removed)
            Assert.DoesNotContain(removed, constants);
        Assert.Equal(new[] { "SeekerActiveTrips", "SeekerPublicTrips", "SeekerJoinRequestsPerMonth", "SeekerNewChatsPerMonth" },
            SeekerPlanKeys.Removed.ToArray());
    }

    [Fact]
    public void PaidNeverBelowFree_InTheSeed()
    {
        foreach (var key in SeekerPlanKeys.All)
            Assert.True(SeekerPlanKeys.PlusDefault(key) >= SeekerPlanKeys.FreeDefault(key), key);
        var free = SeekerPlanKeys.All.ToDictionary(k => k, SeekerPlanKeys.FreeDefault);
        var plus = SeekerPlanKeys.All.ToDictionary(k => k, SeekerPlanKeys.PlusDefault);
        Assert.Null(SeekerPlanValueRules.BelowFree(free, plus));
    }

    [Fact]
    public void ValueRules_KnowEveryKey_AndSwitchesAre0Or1()
    {
        foreach (var key in SeekerPlanKeys.All)
        {
            Assert.NotEqual(key, SeekerPlanValueRules.Label(key));
            Assert.Null(SeekerPlanValueRules.KeyError(key, SeekerPlanKeys.PlusDefault(key)));
        }
        Assert.Equal(
            new[] { "SeekerGenderOnlyTrips", "SeekerNearMe", "SeekerTravelMode", "SeekerProfileViews", "SeekerGroupChat", "SeekerPeopleSearch" },
            SeekerPlanValueRules.Switches.ToArray());
        Assert.Equal("People search and filters", SeekerPlanValueRules.Label(SeekerPlanKeys.PeopleSearch));
        Assert.Equal("People Near You", SeekerPlanValueRules.Label(SeekerPlanKeys.NearMe));
        foreach (var key in SeekerPlanValueRules.Switches)
        {
            Assert.Equal((0, 1), SeekerPlanValueRules.Range(key));
            Assert.NotNull(SeekerPlanValueRules.KeyError(key, 2));
        }
        Assert.NotNull(SeekerPlanValueRules.KeyError(SeekerPlanKeys.Plans, 0));
        Assert.Null(SeekerPlanValueRules.KeyError(SeekerPlanKeys.Events, 0));
        Assert.NotNull(SeekerPlanValueRules.KeyError("SeekerActiveTrips", 2));
    }

    // Only the 1 month plan stays; Seeker Plus is Rs 200.
    [Fact]
    public void SeekerPlus_HasOnePrice_OneMonth_Rs200()
    {
        Assert.Equal(200, SeekerPlanSeed.Price1m);
        Assert.Equal(1, SeekerPlanSeed.CycleMonths);
        Assert.Equal("cycle-1m", SeekerPlanSeed.PlayBasePlanId);
        Assert.Equal("seeker_plus", SeekerPlanSeed.PlayProductId);
        var members = typeof(SeekerPlanSeed).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.Name).ToList();
        Assert.DoesNotContain("Price3mId", members);
        Assert.DoesNotContain("Price12mId", members);
        Assert.DoesNotContain("Price3m", members);
        Assert.DoesNotContain("Price12m", members);
    }

    [Fact]
    public void Seeder_AddsOnePricePerPaidPlan_AndNoOldCycle()
    {
        var seeder = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Data", "DataSeeder.cs"));
        Assert.DoesNotContain("cycle-3m", seeder);
        Assert.DoesNotContain("cycle-12m", seeder);
        Assert.DoesNotContain("CycleMonths = 3", seeder);
        Assert.DoesNotContain("CycleMonths = 12", seeder);
        Assert.Equal(2, CountOf(seeder, "plus.Prices.Add("));
        Assert.Contains("foreach (var key in SeekerPlanKeys.All)", seeder);
        Assert.DoesNotContain("SyncSeekerPlusNewChatsAsync", seeder);
        Assert.DoesNotContain("SyncSeekerGroupChatAsync", seeder);
    }

    // The record the limit services answer with carries every key and what the limit sheet needs.
    [Fact]
    public void SeekerLimitsRecord_CarriesEveryKey()
    {
        var names = typeof(SeekerLimits).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToHashSet();
        foreach (var name in new[]
                 {
                     "IsPlus", "CanUpgrade", "Plans", "Events", "FriendRequestsPerDay", "OpenJoinRequests", "NewChatsPerDay", "GenderOnlyTrips",
                     "NearMe", "TravelMode", "ProfileViews", "GroupChat", "PeopleSearch", "PlanState", "EndsAt", "FreePlans", "PaidPlans",
                     "FreeEvents", "PaidEvents",
                 })
            Assert.Contains(name, names);
        Assert.DoesNotContain("ActiveTrips", names);
        Assert.DoesNotContain("PublicTrips", names);
        Assert.DoesNotContain("JoinRequestsPerMonth", names);
        Assert.DoesNotContain("NewChatsPerMonth", names);
    }

    private static int CountOf(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
