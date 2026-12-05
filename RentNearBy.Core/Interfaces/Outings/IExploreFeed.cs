using System.Globalization;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Interfaces.Outings;

// Which EVENTS a viewer may see in a mixed list (plans are open to everyone): none, the events of his own event city, or
// all of them (Travel mode). SQL: AND (t."Kind" = 'P' OR @allEvents OR t."CityKey" = @eventCity).
public sealed record EventScope(bool AllEvents, long? EventCity)
{
    public static readonly EventScope None = new(false, null);
    public static readonly EventScope All = new(true, null);

    public static EventScope City(long cityKey) => new(false, cityKey);

    // From the viewer's server-resolved event city and the Travel mode SWITCH (never IsPlus).
    public static EventScope Of(long? viewerEventCity, bool travelMode)
        => travelMode ? All : viewerEventCity is { } city ? City(city) : None;

    // For a list of ONE city: events on (All) when that city is the viewer's event city or Travel mode is on, else plans only.
    public EventScope ForCity(long cityKey) => AllEvents || EventCity == cityKey ? All : None;

    // The part of a shared page key: e0 | ec{city} | ea.
    public string KeyPart => AllEvents ? "ea" : EventCity is { } city ? "ec" + city.ToString(CultureInfo.InvariantCulture) : "e0";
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
// lists, and every card comes from the ONE overlay statement of the feed (LivePublic re-checked; the viewer's own outing
// as an owner card; of the others, no block with the owner or a member).
public interface IExploreFeed
{
    // First ids (at most take) of the shared first page of a mixed shape: sort = FeedSorts.Popular (trending) or
    // FeedSorts.Start (upcoming: only what starts within OutingLimits.UpcomingDays). No per-viewer statement.
    Task<IReadOnlyList<Guid>> RailIdsAsync(string sort, EventScope scope, int take, CancellationToken ct = default);

    // The shared first page of public events from anywhere, newest created first: no event scope, no city, no gate. More ids
    // than the rail shows, because the overlay still drops blocked ones. No per-viewer statement.
    Task<IReadOnlyList<Guid>> LatestEventIdsAsync(CancellationToken ct = default);

    // ONE overlay statement for all ids: the cards the viewer may see, in the order of ids. An id that fails the overlay is absent.
    Task<IReadOnlyList<OutingCardDto>> CardsAsync(Guid me, IReadOnlyList<Guid> ids, CancellationToken ct = default);

    // Public events of a district, soonest first (shared id page + ONE overlay statement). cursor = a signed feed cursor or
    // null. No gate here: the caller has already decided that the viewer may see this district.
    Task<PageDto<OutingCardDto>> DistrictEventsAsync(Guid me, Guid districtId, string? cursor, int limit, CancellationToken ct = default);
}
