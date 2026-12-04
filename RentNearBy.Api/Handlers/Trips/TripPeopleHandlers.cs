using System.Globalization;
using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/people (people going to a city) and GET /trips/people/near (People Near You grid). Seeker only. Both share
// ONE read counter per user per minute. Every gate reads a switch of SeekerLimits, never IsPlus; the reader holds the
// privacy rule.
public static class TripPeopleHandlers
{
    private const string DateFormat = "yyyy-MM-dd";

    public static async Task<IResult> Going(
        ClaimsPrincipal principal, HttpContext http, IOutingLimitFacts facts, ISeekerLimits seekerLimits, IPeopleReader people,
        TimeProvider clock, CancellationToken ct,
        long? cityKey = null, string? from = null, string? to = null, string? sort = null, string? active = null, string? gender = null,
        int? ageMin = null, int? ageMax = null, string? cursor = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var now = clock.GetUtcNow().UtcDateTime;
        var parsed = ParseGoing(cityKey, from, to, sort, active, gender, ageMin, ageMax, IstTime.TodayIst(now));
        if (parsed.Field is { } field) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field });
        if (await LimitAsync(http, me, now) is { } denied) return denied;

        if (await facts.HeadAsync(me, ct) is not { } head) return UnauthorizedResponse();
        var viewer = PeopleViewer.Of(head, seekerLimits.ComputeFrom(head));
        var outcome = await people.GoingAsync(viewer, parsed.Query! with { Cursor = cursor }, ct);
        return outcome.Ok ? OkResponse(outcome.Value!) : SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
    }

    public static async Task<IResult> Near(
        ClaimsPrincipal principal, HttpContext http, IOutingLimitFacts facts, ISeekerLimits seekerLimits, IOwnDistrict ownDistrict,
        IPeopleReader people, TimeProvider clock, CancellationToken ct,
        long? cityKey = null, string? cursor = null, int? limit = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (ParseNear(cityKey, limit) is { } field) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field });
        if (await LimitAsync(http, me, clock.GetUtcNow().UtcDateTime) is { } denied) return denied;

        if (await facts.HeadAsync(me, ct) is not { } head) return UnauthorizedResponse();
        var limits = seekerLimits.ComputeFrom(head);
        if (!limits.NearMe) return Plus(PlusFeatures.NearMe, limits);
        var viewer = PeopleViewer.Of(head, limits);

        var own = await ownDistrict.OfViewerAsync(head.Profile?.OwnDistrictId, ct);
        var target = own;
        if (cityKey is { } city)
        {
            target = await ownDistrict.OfCityAsync(city, ct);
            if (target.State == DistrictLookup.UnknownCity) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "cityKey" });
            if (target.State == DistrictLookup.CatalogUnavailable) return SocialHttp.Error(SocialErrorTypes.CityCatalogUnavailable);
            if (!own.SameDistrictAs(target) && !limits.TravelMode) return Plus(PlusFeatures.TravelMode, limits);
        }
        switch (target.State)
        {
            case DistrictLookup.NoOwnDistrict:
                return SocialHttp.Error(SocialErrorTypes.LocationRequired);
            case DistrictLookup.NoDistrict:
                return OkResponse(new PageDto<PersonCardDto>());
        }

        var outcome = await people.NearPageAsync(viewer, target.District!.Id, cursor, limit ?? OutingLimits.PeopleNearPageDefault, ct);
        return outcome.Ok ? OkResponse(outcome.Value!) : SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
    }

    private static Task<IResult?> LimitAsync(HttpContext http, Guid me, DateTime nowUtc)
        => SocialHttp.ReadLimitAsync(http, OutingRateLimits.PeopleWindowKey(me, nowUtc), OutingRateLimits.PeopleReadsPerMinute);

    private static IResult Plus(string feature, SeekerLimits limits)
    {
        var refusal = ExploreOutcome<PageDto<PersonCardDto>>.Plus(feature, limits);
        return SocialHttp.Error(refusal.ErrorType!, refusal.ErrorData);
    }

    public sealed record ParsedGoing(PeopleGoingQuery? Query, string? Field);

    // Pure: the query or the first invalid field.
    public static ParsedGoing ParseGoing(
        long? cityKey, string? from, string? to, string? sort, string? active, string? gender, int? ageMin, int? ageMax, DateOnly todayIst)
    {
        if (cityKey is not > 0) return new ParsedGoing(null, "cityKey");

        DateOnly? f = null, t = null;
        var hasFrom = !string.IsNullOrEmpty(from);
        var hasTo = !string.IsNullOrEmpty(to);
        if (hasFrom || hasTo)
        {
            if (!hasFrom || !TryDate(from, out var fromDate) || fromDate < todayIst.AddDays(-OutingLimits.SearchPastDays))
                return new ParsedGoing(null, "from");
            if (!hasTo || !TryDate(to, out var toDate) || toDate < fromDate
                || toDate.DayNumber - fromDate.DayNumber + 1 > OutingLimits.SearchSpanDaysMax)
                return new ParsedGoing(null, "to");
            f = fromDate;
            t = toDate;
        }

        var s = string.IsNullOrEmpty(sort) ? PeopleSorts.Active : sort;
        if (!PeopleSorts.All.Contains(s)) return new ParsedGoing(null, "sort");
        var a = string.IsNullOrEmpty(active) ? null : active;
        if (a is not null && PeopleActiveFilters.Days(a) is null) return new ParsedGoing(null, "active");
        var g = string.IsNullOrEmpty(gender) ? null : gender;
        if (g is not null && !PeopleGenders.All.Contains(g)) return new ParsedGoing(null, "gender");
        if (ageMin is < OutingLimits.PeopleAgeMin or > OutingLimits.PeopleAgeMax) return new ParsedGoing(null, "ageMin");
        if (ageMax is < OutingLimits.PeopleAgeMin or > OutingLimits.PeopleAgeMax || ageMax < ageMin) return new ParsedGoing(null, "ageMax");

        return new ParsedGoing(new PeopleGoingQuery(cityKey.Value, f, t, s, a, g, ageMin, ageMax), null);
    }

    // Pure: the first invalid field or null. The cursor is checked by the reader (its signature and its list); the reader
    // clamps an accepted limit to the page size.
    public static string? ParseNear(long? cityKey, int? limit)
    {
        if (cityKey is <= 0) return "cityKey";
        return limit is < 1 or > OutingLimits.PeopleNearPageMax ? "limit" : null;
    }

    private static bool TryDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
