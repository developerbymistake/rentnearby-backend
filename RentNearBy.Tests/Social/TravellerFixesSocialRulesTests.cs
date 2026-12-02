using RentNearBy.Api.Validators.Social;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social;

// Owner order 2026-11-28 (USER_APP_ISSUES_2026_11_28.md I-2, I-6, I-9, I-10): the pure numbers and field rules of the social side.
public class TravellerFixesSocialRulesTests
{
    private static readonly DateOnly Today = new(2026, 11, 28);

    [Fact]
    public void Profile_limits_are_two_to_three_interests_and_skills_and_one_to_three_places()
        => Assert.Equal((2, 3, 2, 3, 1, 3), (SocialLimits.InterestsMin, SocialLimits.InterestsMax, SocialLimits.SkillsMin, SocialLimits.SkillsMax,
            SocialLimits.PlacesMin, SocialLimits.PlacesMax));

    [Fact]
    public void Interest_catalog_is_the_eight_owner_options()
        => Assert.Equal(new[] { "Mountains", "Treks", "Adventure", "Food", "Culture", "Spiritual", "Road trips", "Camping" }, SocialCatalog.Interests);

    [Fact]
    public void Interests_and_skills_take_two_or_three_from_the_catalog()
    {
        Assert.Null(SocialRules.CatalogList(["Treks"], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax));
        Assert.NotNull(SocialRules.CatalogList(["Treks", "Food"], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax));
        Assert.Null(SocialRules.CatalogList(["Treks", "Food", "Culture", "Camping"], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax));
        Assert.Null(SocialRules.CatalogList(["Treks", "Beaches"], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax));
        Assert.Null(SocialRules.CatalogList(["Driver"], SocialCatalog.Skills, SocialLimits.SkillsMin, SocialLimits.SkillsMax));
        Assert.NotNull(SocialRules.CatalogList(["Driver", "Cook", "First aid"], SocialCatalog.Skills, SocialLimits.SkillsMin, SocialLimits.SkillsMax));
    }

    [Fact]
    public void Places_visited_are_one_to_three()
    {
        Assert.Empty(SocialRules.Places([])!);
        Assert.NotNull(SocialRules.Places(["Manali", "Shimla", "Kasol"]));
        Assert.Null(SocialRules.Places(["Manali", "Shimla", "Kasol", "Leh"]));
    }

    [Fact]
    public void Interests_skills_and_places_are_optional_but_keep_their_limits_when_sent()
    {
        Assert.Empty(SocialRules.CatalogList([], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax)!);
        Assert.Empty(SocialRules.CatalogList([], SocialCatalog.Skills, SocialLimits.SkillsMin, SocialLimits.SkillsMax)!);
    }

    [Fact]
    public void Onboarding_without_interests_skills_and_places_builds_a_profile()
    {
        var r = new SocialOnboardingRequest { Gender = "Male", BirthMonth = 1, BirthYear = 1995, About = "Love the hills" };
        Assert.True(SocialProfileService.HasOnboarding(r));
        var built = SocialProfileService.Build(Guid.NewGuid(), r, Today);
        Assert.NotNull(built.Profile);
        Assert.Empty(built.Profile!.Interests);
        Assert.Empty(built.Profile.Skills);
        Assert.Empty(built.Profile.Places);
    }

    [Fact]
    public void Onboarding_with_one_interest_is_still_refused()
    {
        var r = new SocialOnboardingRequest { Gender = "Male", BirthMonth = 1, BirthYear = 1995, About = "Hi", Interests = ["Treks"] };
        Assert.Null(SocialProfileService.Build(Guid.NewGuid(), r, Today).Profile);
    }

}
