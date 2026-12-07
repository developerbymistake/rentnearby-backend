using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Interfaces.Outings;

// Which PUBLIC EVENTS of others a viewer may see in a list (plans are open to everyone): none, those of his own district, or
// all of them (Travel mode). SQL: AND (t."Kind" = 'P' OR @allEvents OR t."DistrictId" = @eventDistrict).
public sealed record EventScope(bool AllEvents, Guid? District)
{
    public static readonly EventScope None = new(false, null);
    public static readonly EventScope All = new(true, null);

    public static EventScope InDistrict(Guid districtId) => new(false, districtId);

    // From the viewer's server-resolved own district (an active one) and the Travel mode SWITCH (never IsPlus).
    public static EventScope Of(Guid? ownDistrict, bool travelMode)
        => travelMode ? All : ownDistrict is { } id ? InDistrict(id) : None;

    // The part of a shared page key: e0 | ed{district} | ea.
    public string KeyPart => AllEvents ? "ea" : District is { } id ? "ed" + id.ToString("N") : "e0";
}

// The answer of a gated read: the value, or an error of SocialErrorTypes with its data. A Plus refusal carries the same
// data as every other PlusRequired answer: {feature, canUpgrade, planState}.
public sealed record ExploreOutcome<T>(T? Value, string? ErrorType, object? ErrorData) where T : class
{
    public bool Ok => ErrorType is null;

    public static ExploreOutcome<T> Success(T value) => new(value, null, null);

    public static ExploreOutcome<T> Fail(string type, object? data = null) => new(null, type, data);

    public static ExploreOutcome<T> Field(string field) => Fail(SocialErrorTypes.InvalidPlan, new { field });

    public static ExploreOutcome<T> Plus(string feature, SeekerLimits limits)
        => Fail(SocialErrorTypes.PlusRequired, new { feature, canUpgrade = limits.CanUpgrade, planState = limits.PlanState });
}

// The outing side of Explore and What's Happening, on the feed reader: the rails read the SAME shared first pages as the
// lists, merged with the viewer's own, friends' and invited rows, and every card comes from the ONE overlay statement of the
// feed (list rule re-checked; the viewer's own outing as an owner card; of the others, no block with the owner or a member).
public interface IExploreFeed
{
    // Starts the shared public first pages of the two rails, of Latest Events and (rideDistrict set) of Ride Squads together
    // (none of them uses the request's DbContext). The id reads then take them; the per-viewer statements stay one after another.
    void StartHomePages(EventScope scope, Guid? rideDistrict = null, CancellationToken ct = default);

    // First ids (at most take) of a rail: sort = FeedSorts.Popular (trending, plans only) or FeedSorts.Start (upcoming, plans
    // and rides: only what starts within OutingLimits.UpcomingDays, no open-date plan). Events are served by
    // LatestEventIdsAsync only. One per-viewer statement.
    Task<IReadOnlyList<Guid>> RailIdsAsync(Guid me, string sort, int take, CancellationToken ct = default);

    // The newest created events: the shared public page of the scope plus the viewer's own, friends' and invited events from
    // anywhere. More ids than the rail shows, because the overlay still drops blocked ones. One per-viewer statement.
    Task<IReadOnlyList<Guid>> LatestEventIdsAsync(Guid me, EventScope scope, CancellationToken ct = default);

    // "Ride Squads Near You": the public rides that meet in the district, soonest start first, plus the viewer's own, friends'
    // and invited rides of that district. More ids than the rail shows (the overlay still drops blocked ones). One per-viewer statement.
    Task<IReadOnlyList<Guid>> RideSquadIdsAsync(Guid me, Guid districtId, CancellationToken ct = default);

    // ONE overlay statement for all ids: the cards the viewer may see, in the order of ids. An id that fails the overlay is absent.
    Task<IReadOnlyList<OutingCardDto>> CardsAsync(Guid me, IReadOnlyList<Guid> ids, CancellationToken ct = default);

    // Events of a district, soonest first (shared public id page + the viewer's own rows + ONE overlay statement). cursor = a
    // feed cursor or null. No gate here: the caller has already decided that the viewer may see this district.
    Task<PageDto<OutingCardDto>> DistrictEventsAsync(Guid me, Guid districtId, string? cursor, int limit, CancellationToken ct = default);
}
