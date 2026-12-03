using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Interfaces.People;

// What the reader needs to know about the caller; all of it comes from the caller's ONE head statement (MeHead.Profile) and
// the limits computed from it, so a people read never reads the viewer again.
public sealed record PeopleViewer(
    Guid UserId, string? Gender, bool UnderGenderReview, long? EventCityKey, string? HomeStateName, string? HomeCityName, SeekerLimits Limits)
{
    // head.Profile null (social onboarding not done) = a viewer with no gender, no event city and no home.
    public static PeopleViewer Of(MeHead head, SeekerLimits limits) => new(
        head.UserId, head.Profile?.Gender, head.Profile?.GenderReviewAt is not null, head.Profile?.EventCityKey,
        head.Profile?.HomeStateName, head.Profile?.HomeCityName, limits);
}

// GET /trips/people, already parsed (the handler names the first invalid field). Sort = a PeopleSorts value; Active = a
// PeopleActiveFilters value; Gender = a PeopleGenders value; From / To both set or both null.
public sealed record PeopleGoingQuery(
    long CityKey, DateOnly? From, DateOnly? To, string Sort, string? Active, string? Gender, int? AgeMin, int? AgeMax)
{
    // Any of these needs the PeopleSearch switch (403 PlusRequired peopleSearch without it).
    public bool NeedsPeopleSearch => Sort != PeopleSorts.Active || Active is not null || Gender is not null || AgeMin is not null || AgeMax is not null;
}

// Every list of people. ONE discoverable-person rule for all of them (active seeker with a profile and a name, not the
// viewer, no block either way, not a Friends-only profile, not under gender review, no live social hold, adult).
// A person who is locked for the viewer never leaves this reader: locked answers carry a count only.
public interface IPeopleReader
{
    // Recommended Travellers: 0 or OutingLimits.RecommendedMin..RailMax cards. Nobody to show = an empty list.
    Task<IReadOnlyList<PersonCardDto>> RecommendedAsync(PeopleViewer viewer, CancellationToken ct = default);

    Task<FriendExploreDto> ExploreAsync(PeopleViewer viewer, CancellationToken ct = default);

    // The People Near You block of a district the caller has already gated (own district, or another one with Travel mode).
    // viewer.Limits.NearMe on = state "open", up to RailMax cards and more; off = state "locked", NO person statement,
    // lockedCount = min(pool size without the viewer, PeopleNearLockedMax).
    Task<NearPeopleDto> NearBlockAsync(PeopleViewer viewer, Guid districtId, CancellationToken ct = default);

    // The People Near You grid of an already gated district. Errors: PlusRequired nearMe (switch off), a bad cursor
    // (SocialErrorTypes.InvalidPlan {field:"cursor"}). The depth is capped at OutingLimits.PeopleNearCachedPages pages.
    Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(
        PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default);

    // People going to a city. viewer.Limits.PeopleSearch off: the first PeopleFreeVisible people + lockedCount, and
    // PlusRequired peopleSearch for a query that NeedsPeopleSearch. sort = distance without a viewer event city: InvalidPlan {field:"sort"}.
    Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default);
}
