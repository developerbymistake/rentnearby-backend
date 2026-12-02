using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Outings;

public sealed record OutingGenderRefusal(string ErrorType, string? Reason, string? Feature);

// The one gender rule of an outing. Gender is checked BEFORE Plus, so a man never sees a Plus prompt for women-only.
// The app mirrors it from contract_samples/gender_rule_table.json.
public static class OutingGenderRule
{
    public const string ReasonMen = "men";
    public const string ReasonWomen = "women";
    public const string ReasonOther = "other";

    // Create: Women needs a Female creator AND Plus; Men needs a Male creator; gender Other or missing may create Anyone only.
    public static OutingGenderRefusal? Refusal(string joinGender, string? creatorGender, bool hasPlus)
    {
        if (joinGender == JoinGenders.Anyone) return null;
        var code = Code(creatorGender);
        if (code is null) return new OutingGenderRefusal(SocialErrorTypes.GenderRuleRefused, ReasonOther, null);
        if (code != joinGender)
            return new OutingGenderRefusal(SocialErrorTypes.GenderRuleRefused, code == JoinGenders.Men ? ReasonMen : ReasonWomen, null);
        if (joinGender == JoinGenders.Women && !hasPlus)
            return new OutingGenderRefusal(SocialErrorTypes.PlusRequired, null, PlusFeatures.WomenOnly);
        return null;
    }

    // Join, owner accept, invite accept, link redeem. A gender under review counts as unknown (Anyone only).
    public static bool CanJoin(string joinGender, string? viewerGender, bool genderUnderReview)
        => joinGender == JoinGenders.Anyone || (!genderUnderReview && Code(viewerGender) == joinGender);

    // A link never joins a gender-limited outing directly: it becomes a request the owner sees.
    public static bool LinkJoinsDirectly(string joinGender) => joinGender == JoinGenders.Anyone;

    public static bool NeedsPlus(string joinGender) => joinGender == JoinGenders.Women;

    // M for Male, F for Female, null for Other or no profile.
    public static string? Code(string? gender) => gender switch
    {
        SocialGenders.Male => JoinGenders.Men,
        SocialGenders.Female => JoinGenders.Women,
        _ => null,
    };
}
