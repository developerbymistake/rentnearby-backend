using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services;

// Redis keys for every public feed a plan rank or visibility change can touch.
// Stays and taxis: fixed keys deleted directly + generation keys bumped with INCR (FeedCache, CacheStamp); the feed key
// builders are in StayCache and TaxiCache. No stay or taxi invalidation scans the keyspace.
public static class ListingCacheKeys
{
    public const string RecentStays = "home:recentStays";

    // Stay browse/nearby/nearest of a district; taxi local of a district; taxi route search (district-free).
    public static string StayGen(Guid districtId) => $"stays:gen:{districtId:N}";
    public static string TaxiGen(Guid districtId) => $"taxis:gen:{districtId:N}";
    public const string TaxiSearchGen = "taxis:search:gen";

    // Taxi availability by date: bumped by a day-off save and every booking move; stamps the dated taxi lists and popular routes.
    // District-free readers (route search, popular routes, city browse, route feed) read it.
    public const string TaxiAvailGen = "taxis:avail:gen";
    // The district local browse reads only its own district's key, so a move in one district never flushes another.
    public static string TaxiAvailGenOf(Guid districtId) => $"taxis:avail:gen:{districtId:N}";

    // Every availability bump: the global key plus the keys of the moved listings' districts.
    public static string[] TaxiAvailBumpKeys(IEnumerable<Guid?> districtIds)
        => [TaxiAvailGen, .. districtIds.OfType<Guid>().Distinct().Select(TaxiAvailGenOf)];
    // Admin popular route edits.
    public const string TaxiPopularGen = "taxis:popular:gen";
    public static string TaxiPopular(DateOnly day) => "taxis:popular:" + day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    // Stay nearby/nearest without a district (distance only): one generation for every stay change anywhere.
    public const string StayAllGen = "stays:gen:all";

    // District context payload (district fields + its cities), the only cell-invariant part of /context.
    public static string ContextDistrict(Guid districtId) => $"context:district:{districtId:N}";

    // Fixed keys to delete directly (no scan).
    public static string[] Keys(string kind, Guid districtId) => kind switch
    {
        ListingKinds.Stay => [RecentStays],
        _ => [],
    };

    // Generation keys bumped once per district.
    public static string[] GenKeys(string kind, Guid districtId) => kind switch
    {
        ListingKinds.Stay => [StayGen(districtId)],
        ListingKinds.Taxi => [TaxiGen(districtId)],
        _ => [],
    };

    // District-free generation keys, bumped once per call.
    public static string[] GlobalGenKeys(string kind) => kind switch
    {
        ListingKinds.Taxi => [TaxiSearchGen],
        ListingKinds.Stay => [StayAllGen],
        _ => [],
    };

    // Redis patterns holding the /context DTOs (district id, name, state, businessOnboardingEnabled).
    public static readonly string[] ContextPatterns = ["context:*"];
}
