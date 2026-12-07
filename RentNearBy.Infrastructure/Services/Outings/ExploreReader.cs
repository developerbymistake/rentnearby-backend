using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Outings;

// The two one-call screens: GET /trips/explore (Explore home) and GET /trips/happening (What's Happening), plus the
// destinations grid. Composition only: the viewer comes from ONE head statement, every section from its own seam, and no
// statement count grows with the number of cards. Sections are independent lists; an empty list is sent as [].
public sealed class ExploreReader(
    IOutingLimitFacts facts, ISeekerLimits seekerLimits, IExploreFeed feed, IDestinationCounts destinations,
    IOwnDistrict ownDistrict, IPeopleReader people)
{
    // The caller's user row is gone (the handler answers 401).
    public const string NoUser = "NoUser";

    public async Task<ExploreOutcome<ExploreHomeDto>> HomeAsync(Guid me, CancellationToken ct = default)
    {
        var head = await facts.HeadAsync(me, ct);
        if (head is null) return ExploreOutcome<ExploreHomeDto>.Fail(NoUser);
        var limits = seekerLimits.ComputeFrom(head);
        var mine = await ownDistrict.OfViewerAsync(head.Profile?.OwnDistrictId, ct);
        var scope = EventScope.Of(mine.District?.Id, limits.TravelMode);

        // Neither of these uses the request's DbContext, so both run beside the per-viewer statements below.
        var cities = destinations.TopAsync(ct);
        // Ride Squads: the viewer's OWN district only (Travel mode does not widen "near you"); no district = no statement.
        var rideDistrict = mine.District?.Id;
        feed.StartHomePages(scope, rideDistrict, ct);

        var trendingIds = await feed.RailIdsAsync(me, FeedSorts.Popular, OutingLimits.RailMax, ct);
        var upcomingIds = await feed.RailIdsAsync(me, FeedSorts.Start, OutingLimits.RailMax, ct);
        var latestIds = await feed.LatestEventIdsAsync(me, scope, ct);
        IReadOnlyList<Guid> rideIds = rideDistrict is { } district ? await feed.RideSquadIdsAsync(me, district, ct) : [];
        var latestFirst = latestIds.Take(OutingLimits.LatestEventsFirstRead).ToList();
        var ridesFirst = rideIds.Take(OutingLimits.RideSquadsFirstRead).ToList();
        var cards = await feed.CardsAsync(me, trendingIds.Concat(upcomingIds).Concat(latestFirst).Concat(ridesFirst).Distinct().ToList(), ct);
        var byId = new Dictionary<Guid, OutingCardDto>(cards.Count);
        foreach (var card in cards) byId.TryAdd(card.TripId, card);
        var latest = InOrder(latestFirst, byId);
        var rides = InOrder(ridesFirst, byId);
        // One top-up overlay for both short rails at most (blocked ones left fewer than the rail shows).
        var latestShort = latest.Count < OutingLimits.LatestEventsMax && latestIds.Count > latestFirst.Count;
        var ridesShort = rides.Count < OutingLimits.RideSquadsMax && rideIds.Count > ridesFirst.Count;
        if (latestShort || ridesShort)
        {
            var rest = (latestShort ? latestIds.Skip(latestFirst.Count) : [])
                .Concat(ridesShort ? rideIds.Skip(ridesFirst.Count) : []).Distinct().ToList();
            foreach (var card in await feed.CardsAsync(me, rest, ct)) byId.TryAdd(card.TripId, card);
            if (latestShort) latest = InOrder(latestIds, byId);
            if (ridesShort) rides = InOrder(rideIds, byId);
        }

        var travellers = await people.RecommendedAsync(PeopleViewer.Of(head, limits), ct);
        var top = DestinationRules.Home(await cities, OutingLimits.RailMax);

        return ExploreOutcome<ExploreHomeDto>.Success(new ExploreHomeDto
        {
            Travellers = travellers,
            Trending = InOrder(trendingIds, byId),
            LatestEvents = latest.Take(OutingLimits.LatestEventsMax).ToList(),
            RideSquads = rides.Take(OutingLimits.RideSquadsMax).ToList(),
            Upcoming = InOrder(upcomingIds, byId),
            Destinations = top,
        });
    }

    // GET /trips/destinations: no viewer head needed (no gate) and no per-viewer statement.
    public Task<DestinationsDto> DestinationsAsync(Guid me, int limit, CancellationToken ct = default)
        => DestinationsAsync(me, limit, null, ct);

    // 20 at most per page and no total cap: the whole list is sliced after the anchor city of the cursor.
    public async Task<DestinationsDto> DestinationsAsync(Guid me, int limit, ListPaging.Position? after, CancellationToken ct = default)
    {
        var all = await destinations.TopAsync(ct);
        var page = ListPaging.ByAnchor(all, ListPaging.Size(limit), after, DestinationRules.CursorList,
            d => DestinationRules.AnchorId(d.CityKey));
        return new DestinationsDto { Items = page.Items, NextCursor = page.NextCursor };
    }

    public async Task<ExploreOutcome<HappeningDto>> HappeningAsync(Guid me, long? cityKey, CancellationToken ct = default)
    {
        var head = await facts.HeadAsync(me, ct);
        if (head is null) return ExploreOutcome<HappeningDto>.Fail(NoUser);
        var limits = seekerLimits.ComputeFrom(head);
        var ownId = head.Profile?.OwnDistrictId;

        DistrictAnswer target;
        bool isOwn;
        if (cityKey is not { } city)
        {
            var own = await ownDistrict.OfViewerAsync(ownId, ct);
            if (!own.Found) return ExploreOutcome<HappeningDto>.Fail(SocialErrorTypes.LocationRequired);
            target = own;
            isOwn = true;
        }
        else
        {
            target = await ownDistrict.OfCityAsync(city, ct);
            switch (target.State)
            {
                case DistrictLookup.UnknownCity:
                    return ExploreOutcome<HappeningDto>.Field("cityKey");
                case DistrictLookup.CatalogUnavailable:
                    return ExploreOutcome<HappeningDto>.Fail(SocialErrorTypes.CityCatalogUnavailable);
            }
            // A found target is an active district, so the stored own id alone decides "own": no second district lookup.
            isOwn = target.Found && target.District!.Id == ownId;
            if (!isOwn && !limits.TravelMode) return ExploreOutcome<HappeningDto>.Plus(PlusFeatures.TravelMode, limits);
        }

        if (!target.Found)
        {
            return ExploreOutcome<HappeningDto>.Success(new HappeningDto
            {
                District = null,
                Own = false,
                People = new NearPeopleDto { State = limits.NearMe ? NearPeopleStates.Open : NearPeopleStates.Locked },
                Events = new PageDto<OutingCardDto>(),
            });
        }

        var district = target.District!;
        var events = await feed.DistrictEventsAsync(me, district.Id, null, OutingLimits.PageDefault, ct);
        var near = await people.NearBlockAsync(PeopleViewer.Of(head, limits), district.Id, ct);
        return ExploreOutcome<HappeningDto>.Success(new HappeningDto
        {
            District = new DistrictRefDto { Id = district.Id, Name = district.Name },
            Own = isOwn,
            People = near,
            Events = events,
        });
    }

    internal static IReadOnlyList<OutingCardDto> InOrder(IReadOnlyList<Guid> ids, IReadOnlyDictionary<Guid, OutingCardDto> byId)
    {
        var list = new List<OutingCardDto>(ids.Count);
        foreach (var id in ids)
            if (byId.TryGetValue(id, out var card)) list.Add(card);
        return list;
    }
}
