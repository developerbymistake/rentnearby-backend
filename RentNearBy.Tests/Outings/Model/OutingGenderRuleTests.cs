using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// The 3 x 3 x 2 truth table: creator gender x join gender x Plus.
public class OutingGenderRuleTests
{
    [Theory]
    [InlineData(SocialGenders.Male, "A", false)]
    [InlineData(SocialGenders.Male, "A", true)]
    [InlineData(SocialGenders.Female, "A", false)]
    [InlineData(SocialGenders.Female, "A", true)]
    [InlineData(SocialGenders.Other, "A", false)]
    [InlineData(SocialGenders.Other, "A", true)]
    [InlineData(null, "A", false)]
    [InlineData(SocialGenders.Male, "M", false)]
    [InlineData(SocialGenders.Male, "M", true)]
    [InlineData(SocialGenders.Female, "F", true)]
    public void Allowed(string? creator, string joinGender, bool plus)
        => Assert.Null(OutingGenderRule.Refusal(joinGender, creator, plus));

    [Theory]
    [InlineData(SocialGenders.Male, "F", false, OutingGenderRule.ReasonMen)]
    [InlineData(SocialGenders.Male, "F", true, OutingGenderRule.ReasonMen)]
    [InlineData(SocialGenders.Female, "M", false, OutingGenderRule.ReasonWomen)]
    [InlineData(SocialGenders.Female, "M", true, OutingGenderRule.ReasonWomen)]
    [InlineData(SocialGenders.Other, "M", false, OutingGenderRule.ReasonOther)]
    [InlineData(SocialGenders.Other, "M", true, OutingGenderRule.ReasonOther)]
    [InlineData(SocialGenders.Other, "F", false, OutingGenderRule.ReasonOther)]
    [InlineData(SocialGenders.Other, "F", true, OutingGenderRule.ReasonOther)]
    [InlineData(null, "F", true, OutingGenderRule.ReasonOther)]
    [InlineData("", "M", true, OutingGenderRule.ReasonOther)]
    public void RefusedByGender_WhateverThePlan(string? creator, string joinGender, bool plus, string reason)
    {
        var refusal = OutingGenderRule.Refusal(joinGender, creator, plus);
        Assert.NotNull(refusal);
        Assert.Equal(SocialErrorTypes.GenderRuleRefused, refusal.ErrorType);
        Assert.Equal(reason, refusal.Reason);
        Assert.Null(refusal.Feature);
    }

    [Fact]
    public void WomenOnly_ByAWomanWithoutPlus_AsksForPlus()
    {
        var refusal = OutingGenderRule.Refusal(JoinGenders.Women, SocialGenders.Female, hasPlus: false);
        Assert.NotNull(refusal);
        Assert.Equal(SocialErrorTypes.PlusRequired, refusal.ErrorType);
        Assert.Equal(PlusFeatures.WomenOnly, refusal.Feature);
        Assert.Null(refusal.Reason);
    }

    [Fact]
    public void AManNeverGetsAPlusPromptForWomenOnly()
    {
        foreach (var plus in new[] { false, true })
            Assert.Equal(SocialErrorTypes.GenderRuleRefused, OutingGenderRule.Refusal(JoinGenders.Women, SocialGenders.Male, plus)!.ErrorType);
    }

    [Fact]
    public void MenOnly_NeedsNoPlus() => Assert.False(OutingGenderRule.NeedsPlus(JoinGenders.Men));

    [Theory]
    [InlineData("A", SocialGenders.Male, false, true)]
    [InlineData("A", SocialGenders.Other, true, true)]
    [InlineData("A", null, false, true)]
    [InlineData("M", SocialGenders.Male, false, true)]
    [InlineData("M", SocialGenders.Male, true, false)]
    [InlineData("M", SocialGenders.Female, false, false)]
    [InlineData("M", SocialGenders.Other, false, false)]
    [InlineData("F", SocialGenders.Female, false, true)]
    [InlineData("F", SocialGenders.Female, true, false)]
    [InlineData("F", SocialGenders.Male, false, false)]
    [InlineData("F", null, false, false)]
    public void CanJoin_AGenderUnderReviewCountsAsUnknown(string joinGender, string? viewer, bool underReview, bool expected)
        => Assert.Equal(expected, OutingGenderRule.CanJoin(joinGender, viewer, underReview));

    [Theory]
    [InlineData("A", true)]
    [InlineData("M", false)]
    [InlineData("F", false)]
    public void ALinkJoinsDirectlyOnlyOnAnAnyoneOuting(string joinGender, bool direct)
        => Assert.Equal(direct, OutingGenderRule.LinkJoinsDirectly(joinGender));

    // The app mirrors the rule from this sample; the two can never drift.
    [Fact]
    public void GenderRuleTableSample_EqualsTheRule_AndHoldsAll18Rows()
    {
        var table = OutingModel.Sample("gender_rule_table.json");
        var create = table["create"]!.AsArray();
        Assert.Equal(18, create.Count);
        Assert.Equal(18, create.Select(r => $"{r!["creatorGender"]}|{r["joinGender"]}|{r["hasPlus"]}").Distinct().Count());
        foreach (var row in create)
        {
            var refusal = OutingGenderRule.Refusal(
                (string)row!["joinGender"]!, (string)row["creatorGender"]!, (bool)row["hasPlus"]!);
            Assert.Equal((bool)row["allowed"]!, refusal is null);
            Assert.Equal((string?)row["errorType"], refusal?.ErrorType);
            Assert.Equal((string?)row["reason"], refusal?.Reason);
            Assert.Equal((string?)row["feature"], refusal?.Feature);
        }
        foreach (var row in table["join"]!.AsArray())
            Assert.Equal((bool)row!["canJoin"]!,
                OutingGenderRule.CanJoin((string)row["joinGender"]!, (string)row["viewerGender"]!, (bool)row["underReview"]!));
    }
}
