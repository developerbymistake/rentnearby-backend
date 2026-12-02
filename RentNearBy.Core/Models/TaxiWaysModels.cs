using RentNearBy.Core.Interfaces;
using System.Globalization;
using System.Text.RegularExpressions;
using RentNearBy.Core.Utils;

namespace RentNearBy.Core.Models;

public sealed class TaxiWaysOptions
{
    public const string Section = "TaxiWays";

    public double SamePlaceMeters { get; set; } = 5000;
    // Not-covered-area guard only (a pin farther than this from every live city has no city); the single nearest city still wins.
    public double CityResolveMeters { get; set; } = 30000;
    // A hop that does not bring the traveller closer is kept only while the whole way stays within this times the straight line.
    public double DetourFactor { get; set; } = 1.5;

    public int MaxCars { get; set; } = 3;
    public int MaxPlans { get; set; } = 5;
    public int TopDrivers { get; set; } = 10;
    public int TopDriversPerLeg { get; set; } = 3;
    public int DetailDriversPerLeg { get; set; } = 10;
    public int MaxExpansions { get; set; } = 20_000;

    public int PlanCacheMinutes { get; set; } = 10;
    public int DestCacheMinutes { get; set; } = 5;
    public int MemoryCacheSeconds { get; set; } = 60;
    public int AvailableCacheSeconds { get; set; } = 120;
    public int RebuildSafetyMinutes { get; set; } = 10;

    public int SearchPerMinute { get; set; } = 60;
    public double ReachMaxKm { get; set; } = 400;
    public int MaxStays { get; set; } = 6;
    public int MaxLocalTaxis { get; set; } = 10;
    public int MaxDaysAhead { get; set; } = 365;
    public int MaxPeople { get; set; } = 12;
    public int DefaultPeople { get; set; } = 2;
    public int LegPageSize { get; set; } = 8;
    public int LegPageSizeMax { get; set; } = 20;
}

public static class TaxiWaysErrorTypes
{
    public const string TaxiWaysUnavailable = "TaxiWaysUnavailable";
    public const string PlanNotFound = "PlanNotFound";
    public const string LegNotFound = "LegNotFound";
    public const string InvalidDate = "InvalidDate";
}

public static class TaxiWaysSorts
{
    public const string BestFit = "bestFit";
    public const string LowestPrice = "lowestPrice";

    public static bool IsValid(string? sort) => sort is BestFit or LowestPrice;
}

public static class TaxiWaysBestKinds
{
    public const string Driver = "driver";
    public const string Plan = "plan";
}

// A way = a driver all the way or a plan of cars reaching the destination (the app's hasWays). Local taxis of the
// destination city and the nearest reaching place are not ways.
public static class TaxiWaysAvailability
{
    public static bool HasWay(RentNearBy.Core.DTOs.Responses.TaxiWaysResultDto? core) =>
        core != null && (core.AllTheWay.Count > 0 || core.Plans.Count > 0);
}

public sealed class TaxiWaysUnavailableException() : Exception("Ways to go are not available right now");

public sealed record TaxiWaysQuery(
    double FromLat, double FromLng, double ToLat, double ToLng, int People,
    bool FromMyLocation = false, string? FromName = null, string? ToName = null);

// ExcludeRoute is the previous car's route of a journey: it is never offered again as the next car.
public sealed record LegDriverQuery(
    int People, short? MinSeats = null, string? Category = null, bool RepliesInApp = false,
    string Sort = TaxiWaysSorts.BestFit, int Page = 1, int PageSize = 8,
    Guid? ExcludeRoute = null);

public readonly record struct TaxiWaysPoint(double Lat, double Lng);

// One public route with its taxi, as loaded per rebuild. A route is city to city: its two ends only.
public sealed class TaxiWaysSourceRow
{
    public Guid RouteId { get; set; }
    public Guid TaxiId { get; set; }
    public Guid UserId { get; set; }
    public string? DriverName { get; set; }
    public string? VehicleTypeName { get; set; }
    public string? VehicleCategory { get; set; }
    public short? Seats { get; set; }
    public string? PlateDisplay { get; set; }
    public string? DisplayPhotoUrl { get; set; }
    public Guid? CityId { get; set; }
    public string? CityName { get; set; }
    public double? BaseLat { get; set; }
    public double? BaseLng { get; set; }
    public int? LocalDayRate { get; set; }
    public short PriorityRank { get; set; }
    public bool IsFeatured { get; set; }
    public string TripReplyLabel { get; set; } = TaxiTripReplyLabels.New;
    public string FromName { get; set; } = string.Empty;
    public double FromLat { get; set; }
    public double FromLng { get; set; }
    public string ToName { get; set; } = string.Empty;
    public double ToLat { get; set; }
    public double ToLng { get; set; }
    public int Fare { get; set; }
    public string TripType { get; set; } = TaxiTripTypes.OneWay;
}

public sealed class TaxiWaysPlace
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public double Lat { get; init; }
    public double Lng { get; init; }
    public long? CityKey { get; init; }
    public Guid? DistrictId { get; set; }
}

public sealed class TaxiWaysDriver
{
    public Guid TaxiId { get; init; }
    public Guid UserId { get; init; }
    public string? DriverName { get; init; }
    public string? VehicleTypeName { get; init; }
    public string? VehicleCategory { get; init; }
    public short? Seats { get; init; }
    public string? PlateDisplay { get; init; }
    // Raw stored url; TaxiWaysMapper.Driver applies the list thumb.
    public string? DisplayPhotoUrl { get; init; }
    public Guid? CityId { get; init; }
    public string? CityName { get; init; }
    public double? BaseLat { get; init; }
    public double? BaseLng { get; init; }
    public int? LocalDayRate { get; init; }
    public short PriorityRank { get; init; }
    public bool IsFeatured { get; init; }
    public string TripReplyLabel { get; init; } = TaxiTripReplyLabels.New;
}

// A route as the network sees it: its two end places (city to city).
public sealed class TaxiWaysRouteLine
{
    public Guid RouteId { get; init; }
    public Guid TaxiId { get; init; }
    public string FromName { get; init; } = string.Empty;
    public string ToName { get; init; } = string.Empty;
    public string FromPlace { get; init; } = string.Empty;
    public string ToPlace { get; init; } = string.Empty;
    // Every place within SamePlaceMeters of the route's own end point, the nearest (FromPlace / ToPlace) first.
    public IReadOnlyList<string> FromPlaces { get; init; } = [];
    public IReadOnlyList<string> ToPlaces { get; init; } = [];
    public int Fare { get; init; }
    public string TripType { get; init; } = TaxiTripTypes.OneWay;
}

// Undirected: FromPlace/ToPlace follow the route's stored direction (FromPlace = the route's From end).
public sealed class TaxiWaysLink
{
    public Guid RouteId { get; init; }
    public Guid TaxiId { get; init; }
    public string FromPlace { get; init; } = string.Empty;
    public string ToPlace { get; init; } = string.Empty;
    public int Fare { get; init; }
    public string TripType { get; init; } = TaxiTripTypes.OneWay;
    // Relay only: the change place between the parts.
    public IReadOnlyList<string> Via { get; init; } = [];
    // One driver's consecutive routes joined at a change place (a relay): the parts, in riding order. Empty for a plain link.
    public IReadOnlyList<TaxiWaysLink> Relay { get; init; } = [];

    public string OtherEnd(string key) => FromPlace == key ? ToPlace : FromPlace;
    public bool Touches(string key) => FromPlace == key || ToPlace == key;
}

public sealed class TaxiWaysNetworkSnapshot
{
    public string Version { get; init; } = string.Empty;
    public DateTime BuiltAt { get; init; }
    public Dictionary<string, TaxiWaysPlace> Places { get; init; } = new();
    public List<TaxiWaysLink> Links { get; init; } = new();
    public Dictionary<string, List<int>> Adjacency { get; init; } = new();
    public Dictionary<string, List<int>> Pairs { get; init; } = new();
    public Dictionary<Guid, TaxiWaysDriver> Drivers { get; init; } = new();
    public Dictionary<Guid, TaxiWaysRouteLine> Routes { get; init; } = new();
    public Dictionary<long, List<string>> PlaceGrid { get; init; } = new();
    // Every live Atlas city (not only those with a route), for resolving a pin to its single nearest city.
    public Dictionary<long, List<TripCityInfo>> CityGrid { get; init; } = new();
    // The Atlas catalog was never available when this snapshot was built (clusters only); it is retried soon.
    public bool CitiesMissing { get; init; }
    // Route ends were placed by their parent city (not the nearest one); part of every cache key.
    public bool ParentResolved { get; init; }

    public IEnumerable<TaxiWaysLink> LinksAt(string placeKey) =>
        Adjacency.TryGetValue(placeKey, out var list) ? list.Select(i => Links[i]) : [];

    public IEnumerable<TaxiWaysLink> LinksBetweenPlaces(string a, string b) =>
        Pairs.TryGetValue(TaxiWaysKeys.PairKey(a, b), out var list) ? list.Select(i => Links[i]) : [];
}

// A resolved traveller end: a snapshot place, or a virtual point (no links: a route only joins its two end cities).
public sealed class TaxiWaysAnchor
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public double Lat { get; init; }
    public double Lng { get; init; }
    public TaxiWaysPlace? Place { get; init; }
    public bool MyLocation { get; init; }

    public bool Resolved => Place != null;
}

public sealed record TaxiWaysCandidate(TaxiWaysDriver Driver, TaxiWaysLink Link, bool Reversed, bool BasedHere);

public sealed record TaxiWaysStop(string Key, string Name, double Lat, double Lng);

public sealed class TaxiWaysLegResult
{
    public int Index { get; init; }
    public string LegKey { get; init; } = string.Empty;
    public TaxiWaysStop From { get; init; } = null!;
    public TaxiWaysStop To { get; init; } = null!;
    // All taxis on this stretch, one row per taxi, ranked.
    public List<TaxiWaysCandidate> Drivers { get; init; } = new();

    // People in the group; 0 = unknown (one car).
    public int People { get; init; }
    // Ranked drivers the group may be split over (the plan detail shows this many).
    public int CoverPool { get; init; } = 10;

    private SeatCoverResult? _cover;

    public TaxiWaysCandidate Top => Drivers[0];
    // The distinct cars that carry the group at the least cost (TaxiSeatCover).
    public SeatCoverResult Cover => _cover ??= TaxiSeatCover.Solve(
        Drivers.Take(Math.Max(1, CoverPool)).Select((c, i) => new SeatOption(i, c.Driver.Seats, c.Link.Fare)).ToList(), People);
    public IReadOnlyList<TaxiWaysCandidate> CoverDrivers => Cover.Chosen.Select(i => Drivers[i]).ToList();
    public int CarsNeeded => Cover.Cars;
    // The fare of the whole stretch for the group: the sum over the chosen cars.
    public int ListedFare => Cover.Fare;
    public string? SeatsNote => Cover.Chosen.Count > 1
        ? TaxiWaysRanking.CoverNote(People, CoverDrivers.Select(c => c.Driver.Seats))
        : TaxiWaysRanking.SeatsNote(People, Top.Driver.Seats);
}

public sealed class TaxiWaysPlan
{
    public string PlanKey { get; init; } = string.Empty;
    public List<TaxiWaysLegResult> Legs { get; init; } = new();

    public int Cars => Legs.Count;
    public int Total => Legs.Sum(l => l.ListedFare);
}

public sealed class TaxiWaysSearchResult
{
    public TaxiWaysAnchor From { get; init; } = null!;
    public TaxiWaysAnchor To { get; init; } = null!;
    public List<TaxiWaysCandidate> AllTheWay { get; init; } = new();
    public List<TaxiWaysPlan> Plans { get; init; } = new();
    public bool Truncated { get; set; }
    public int Expansions { get; set; }
}

public static class TaxiWaysKeys
{
    public const string Ver = "taxi:ways:ver";
    public const int NameSlugMax = 24;
    private const string PlanPrefix = "p1";
    private const string LegPrefix = "l1";
    private static readonly Regex KeyShape = new(@"^[A-Za-z0-9:_.~-]{3,200}$", RegexOptions.CultureInvariant);

    public static bool IsValidKey(string? key) => key != null && KeyShape.IsMatch(key);

    public static string PlaceKeyAtlas(long cityKey) => "a" + cityKey.ToString(CultureInfo.InvariantCulture);

    public static string PlaceKeyCluster(string name, double lat, double lng)
    {
        var slug = SearchKeys.Fold(name).Replace(' ', '_');
        if (slug.Length > NameSlugMax) slug = slug[..NameSlugMax].TrimEnd('_');
        if (slug.Length == 0) slug = "place";
        return $"c{slug}:{F2(lat)}:{F2(lng)}";
    }

    public static string VirtualKey(double lat, double lng, bool myLocation) =>
        $"{(myLocation ? "m" : "v")}:{F3(lat)}:{F3(lng)}";

    // A resolved place carrying the traveller's exact pin ("a210000001:p29.218:79.542"), so plan and leg keys re-query the same drivers.
    public static string Pinned(string key, double lat, double lng) => $"{key}:p{F3(lat)}:{F3(lng)}";

    public static bool TryParsePinned(string key, out string baseKey, out double lat, out double lng)
    {
        baseKey = key; lat = lng = 0;
        if (IsVirtual(key)) return false;
        var i = key.IndexOf(":p", StringComparison.Ordinal);
        if (i <= 0) return false;
        var parts = key[(i + 2)..].Split(':');
        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lng)
            || lat is < -90 or > 90 || lng is < -180 or > 180) return false;
        baseKey = key[..i];
        return true;
    }

    public static bool IsVirtual(string key) => key.StartsWith("v:", StringComparison.Ordinal) || key.StartsWith("m:", StringComparison.Ordinal);

    public static bool TryParseVirtual(string key, out double lat, out double lng, out bool myLocation)
    {
        lat = lng = 0;
        myLocation = key.StartsWith("m:", StringComparison.Ordinal);
        if (!IsVirtual(key)) return false;
        var parts = key.Split(':');
        return parts.Length == 3
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out lng)
            && lat is >= -90 and <= 90 && lng is >= -180 and <= 180;
    }

    public static string PlanKey(IReadOnlyList<string> placeKeys) => PlanPrefix + "~" + string.Join('~', placeKeys);

    public static string LegKey(string from, string to) => $"{LegPrefix}~{from}~{to}";

    public static bool TryParsePlanKey(string? planKey, out List<string> placeKeys, int maxCars = 3)
    {
        placeKeys = new List<string>();
        if (!IsValidKey(planKey)) return false;
        var parts = planKey!.Split('~');
        if (parts[0] != PlanPrefix || parts.Length < 3 || parts.Length > maxCars + 2) return false;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || placeKeys.Contains(parts[i])) return false;
            placeKeys.Add(parts[i]);
        }
        return true;
    }

    public static bool TryParseLegKey(string? legKey, out string from, out string to)
    {
        from = to = string.Empty;
        if (!IsValidKey(legKey)) return false;
        var parts = legKey!.Split('~');
        if (parts.Length != 3 || parts[0] != LegPrefix || parts[1].Length == 0 || parts[2].Length == 0 || parts[1] == parts[2])
            return false;
        from = parts[1];
        to = parts[2];
        return true;
    }

    public static string PairKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;

    public static string Plan(string ver, string from, string to, int people) => $"taxi:ways:{ver}:{from}:{to}:{people}";
    public static string Dest(string ver, string to) => $"taxi:ways:dest:{ver}:{to}";

    // One answer per ~110 m cell of each end (the VirtualKey grid), so taps near the same pin share it.
    public static string Available(string ver, double fromLat, double fromLng, double toLat, double toLng, int people, bool myLocation) =>
        $"taxi:ways:avail:{ver}:{(myLocation ? "m" : "v")}:{F3(fromLat)}:{F3(fromLng)}:{F3(toLat)}:{F3(toLng)}:{people}";

    private static string F2(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
    private static string F3(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
}

public static class TaxiWaysGeo
{
    private const double MetresPerDegLat = 110_540;
    private const double MetresPerDegLng = 111_320;

    public static double DistanceMeters(TaxiWaysPoint a, TaxiWaysPoint b) => TaxiGeo.DistanceMeters(a.Lat, a.Lng, b.Lat, b.Lng);

    // 0.1 degree cells.
    public static long Cell(int latCell, int lngCell) => ((long)latCell << 32) | (uint)lngCell;
    public static int CellOf(double degrees) => (int)Math.Floor(degrees * 10);

    // Cells needed to cover a radius around a latitude (lng cells shrink towards the poles).
    public static (int Lat, int Lng) CellReach(double lat, double meters)
    {
        var latReach = (int)Math.Ceiling(meters / (MetresPerDegLat * 0.1));
        var cos = Math.Max(0.2, Math.Cos(lat * Math.PI / 180));
        var lngReach = (int)Math.Ceiling(meters / (MetresPerDegLng * cos * 0.1));
        return (latReach, lngReach);
    }

    public static IEnumerable<long> CellsAround(double lat, double lng, double meters)
    {
        var (rLat, rLng) = CellReach(lat, meters);
        var cLat = CellOf(lat); var cLng = CellOf(lng);
        for (var i = cLat - rLat; i <= cLat + rLat; i++)
            for (var j = cLng - rLng; j <= cLng + rLng; j++)
                yield return Cell(i, j);
    }
}

public static class TaxiWaysRanking
{
    public static bool SeatsFit(TaxiWaysDriver d, int people) => d.Seats.HasValue && d.Seats.Value >= people;

    // One car per started group of `seats`; unknown seats or people = one car.
    public static int CarsNeeded(int people, short? seats)
        => seats is > 0 && people > 0 ? Math.Max(1, (int)Math.Ceiling(people / (double)seats.Value)) : 1;

    public static string? SeatsNote(int people, short? seats)
    {
        var cars = CarsNeeded(people, seats);
        return cars > 1 ? $"Seats {seats} · {cars} cars for {people}" : null;
    }

    // Several distinct cars for one group: "Seats 7 + 4 · 2 cars for 10".
    public static string CoverNote(int people, IEnumerable<short?> seats)
    {
        var list = seats.ToList();
        return $"Seats {string.Join(" + ", list.Select(s => s?.ToString(CultureInfo.InvariantCulture) ?? "?"))} · {list.Count} cars for {people}";
    }

    // Best fit: seats for the group, (based here), replies in app, plan rank, fare, id.
    public static IComparer<TaxiWaysCandidate> Compare(int people, bool basedHereFirst = false) =>
        Comparer<TaxiWaysCandidate>.Create((x, y) => BestFit(x, y, people, basedHereFirst));

    public static IComparer<TaxiWaysCandidate> LowestPrice(int people) =>
        Comparer<TaxiWaysCandidate>.Create((x, y) =>
        {
            var c = x.Link.Fare.CompareTo(y.Link.Fare);
            return c != 0 ? c : BestFit(x, y, people, false);
        });

    public static int BestFit(TaxiWaysCandidate x, TaxiWaysCandidate y, int people, bool basedHereFirst)
    {
        var c = SeatsFit(y.Driver, people).CompareTo(SeatsFit(x.Driver, people));
        if (c != 0) return c;
        if (basedHereFirst)
        {
            c = y.BasedHere.CompareTo(x.BasedHere);
            if (c != 0) return c;
        }
        c = (y.Driver.TripReplyLabel == TaxiTripReplyLabels.App).CompareTo(x.Driver.TripReplyLabel == TaxiTripReplyLabels.App);
        if (c != 0) return c;
        c = y.Driver.PriorityRank.CompareTo(x.Driver.PriorityRank);
        if (c != 0) return c;
        c = x.Link.Fare.CompareTo(y.Link.Fare);
        if (c != 0) return c;
        c = x.Driver.TaxiId.CompareTo(y.Driver.TaxiId);
        return c != 0 ? c : x.Link.RouteId.CompareTo(y.Link.RouteId);
    }
}

public static class TaxiWaysClustering
{
    private readonly record struct EndPoint(int Row, bool IsFrom, string Name, double Lat, double Lng);

    // Route ends with no Atlas city near them, grouped without depending on input order or names: the densest end
    // (most other ends within SamePlaceMeters; ties by lat, lng, route id, side) becomes a centre, every free end within
    // SamePlaceMeters of it joins, repeat. A centre is a real end point and never moves, so every member is within
    // SamePlaceMeters of the stored place (the radius journey refresh matches with).
    private static List<(EndPoint Centre, List<EndPoint> Members)> GroupEnds(
        IReadOnlyList<EndPoint> ends, Func<EndPoint, Guid> routeOf, double meters)
    {
        var grid = new Dictionary<long, List<int>>();
        for (var i = 0; i < ends.Count; i++)
        {
            var cell = TaxiWaysGeo.Cell(TaxiWaysGeo.CellOf(ends[i].Lat), TaxiWaysGeo.CellOf(ends[i].Lng));
            if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = new();
            list.Add(i);
        }

        List<int> Near(int i)
        {
            var e = ends[i];
            var near = new List<int>();
            foreach (var cell in TaxiWaysGeo.CellsAround(e.Lat, e.Lng, meters))
                if (grid.TryGetValue(cell, out var list))
                    foreach (var j in list)
                        if (TaxiGeo.DistanceMeters(e.Lat, e.Lng, ends[j].Lat, ends[j].Lng) <= meters) near.Add(j);
            return near;
        }

        var neighbours = Enumerable.Range(0, ends.Count).Select(Near).ToList();
        var order = Enumerable.Range(0, ends.Count).ToList();
        order.Sort((a, b) =>
        {
            var c = neighbours[b].Count.CompareTo(neighbours[a].Count);
            if (c != 0) return c;
            c = ends[a].Lat.CompareTo(ends[b].Lat);
            if (c != 0) return c;
            c = ends[a].Lng.CompareTo(ends[b].Lng);
            if (c != 0) return c;
            c = routeOf(ends[a]).CompareTo(routeOf(ends[b]));
            return c != 0 ? c : ends[b].IsFrom.CompareTo(ends[a].IsFrom);
        });
        var rank = new int[ends.Count];
        for (var i = 0; i < order.Count; i++) rank[order[i]] = i;

        var taken = new bool[ends.Count];
        var groups = new List<(EndPoint, List<EndPoint>)>();
        foreach (var i in order)
        {
            if (taken[i]) continue;
            var members = neighbours[i].Where(j => !taken[j]).OrderBy(j => rank[j]).ToList();
            foreach (var j in members) taken[j] = true;
            groups.Add((ends[i], members.Select(j => ends[j]).ToList()));
        }
        return groups;
    }

    // The most common name among the members; a tie goes to the member nearest the centre in group order.
    private static string NameOf(EndPoint centre, IReadOnlyList<EndPoint> members)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var first = new List<string>();
        foreach (var m in members)
        {
            var name = (m.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            if (!counts.TryGetValue(name, out var n)) first.Add(name);
            counts[name] = n + 1;
        }
        if (first.Count == 0) return (centre.Name ?? string.Empty).Trim();
        return first.OrderByDescending(n => counts[n]).ThenBy(n => first.IndexOf(n)).First();
    }

    public static TaxiWaysNetworkSnapshot Build(
        IReadOnlyList<TaxiWaysSourceRow> rows, IReadOnlyList<TripCityInfo>? atlasCities,
        TaxiWaysOptions o, string version, DateTime builtAt, bool citiesMissing = false,
        Func<double, double, TripCityInfo?>? endCity = null)
    {
        var places = new Dictionary<string, TaxiWaysPlace>(StringComparer.Ordinal);
        var fromPlaceOf = new string[rows.Count];
        var toPlaceOf = new string[rows.Count];

        var atlasGrid = new Dictionary<long, List<TripCityInfo>>();
        foreach (var city in atlasCities ?? [])
        {
            if (city.Latitude is < -90 or > 90 || city.Longitude is < -180 or > 180) continue;
            var cell = TaxiWaysGeo.Cell(TaxiWaysGeo.CellOf(city.Latitude), TaxiWaysGeo.CellOf(city.Longitude));
            if (!atlasGrid.TryGetValue(cell, out var list)) atlasGrid[cell] = list = new();
            list.Add(city);
        }

        var unmatched = new List<EndPoint>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            foreach (var end in new[] { new EndPoint(i, true, r.FromName, r.FromLat, r.FromLng), new EndPoint(i, false, r.ToName, r.ToLat, r.ToLng) })
            {
                var city = endCity?.Invoke(end.Lat, end.Lng);
                // A route end joins a city only when the geocoder names that city as its parent or the end sits in the city (SamePlaceMeters); else it keeps its own place.
                city ??= NearestAtlas(atlasGrid, end.Lat, end.Lng, o.SamePlaceMeters);
                if (city == null) { unmatched.Add(end); continue; }
                var key = TaxiWaysKeys.PlaceKeyAtlas(city.CityKey);
                if (!places.ContainsKey(key))
                    places[key] = new TaxiWaysPlace { Key = key, Name = city.Name, Lat = city.Latitude, Lng = city.Longitude, CityKey = city.CityKey };
                if (end.IsFrom) fromPlaceOf[i] = key; else toPlaceOf[i] = key;
            }
        }

        var usedKeys = new HashSet<string>(places.Keys, StringComparer.Ordinal);
        foreach (var (centre, members) in GroupEnds(unmatched, e => rows[e.Row].RouteId, o.SamePlaceMeters))
        {
            var name = NameOf(centre, members);
            var key = TaxiWaysKeys.PlaceKeyCluster(name, centre.Lat, centre.Lng);
            var unique = key; var n = 2;
            while (!usedKeys.Add(unique)) unique = $"{key}-{n++}";
            places[unique] = new TaxiWaysPlace { Key = unique, Name = name.Length == 0 ? TaxiWaysLabels.Stop : name, Lat = centre.Lat, Lng = centre.Lng };
            foreach (var m in members)
                if (m.IsFrom) fromPlaceOf[m.Row] = unique; else toPlaceOf[m.Row] = unique;
        }

        var placeGrid = new Dictionary<long, List<string>>();
        foreach (var place in places.Values)
        {
            var cell = TaxiWaysGeo.Cell(TaxiWaysGeo.CellOf(place.Lat), TaxiWaysGeo.CellOf(place.Lng));
            if (!placeGrid.TryGetValue(cell, out var list)) placeGrid[cell] = list = new();
            list.Add(place.Key);
        }

        var drivers = new Dictionary<Guid, TaxiWaysDriver>();
        var routes = new Dictionary<Guid, TaxiWaysRouteLine>();
        var links = new List<TaxiWaysLink>();

        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!drivers.ContainsKey(r.TaxiId))
                drivers[r.TaxiId] = new TaxiWaysDriver
                {
                    TaxiId = r.TaxiId, UserId = r.UserId, DriverName = r.DriverName, VehicleTypeName = r.VehicleTypeName,
                    VehicleCategory = r.VehicleCategory, Seats = r.Seats, PlateDisplay = r.PlateDisplay, DisplayPhotoUrl = r.DisplayPhotoUrl, CityId = r.CityId,
                    CityName = r.CityName, BaseLat = r.BaseLat, BaseLng = r.BaseLng, LocalDayRate = r.LocalDayRate,
                    PriorityRank = r.PriorityRank, IsFeatured = r.IsFeatured, TripReplyLabel = r.TripReplyLabel,
                };

            var fromKey = fromPlaceOf[i];
            var toKey = toPlaceOf[i];
            if (fromKey == toKey || routes.ContainsKey(r.RouteId)) continue;

            // A route end belongs to exactly one place: the nearest Atlas city (or cluster). No neighbouring places.
            IReadOnlyList<string> fromPlaces = [fromKey];
            IReadOnlyList<string> toPlaces = [toKey];
            routes[r.RouteId] = new TaxiWaysRouteLine
            {
                RouteId = r.RouteId, TaxiId = r.TaxiId, FromName = r.FromName, ToName = r.ToName,
                FromPlace = fromKey, ToPlace = toKey, FromPlaces = fromPlaces, ToPlaces = toPlaces, Fare = r.Fare, TripType = r.TripType,
            };

            // City to city: one link between the route's two end places, nothing along the road.
            links.Add(new TaxiWaysLink
            {
                RouteId = r.RouteId, TaxiId = r.TaxiId, FromPlace = fromKey, ToPlace = toKey, Fare = r.Fare, TripType = r.TripType,
            });
        }

        var adjacency = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var pairs = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < links.Count; i++)
        {
            var l = links[i];
            Add(adjacency, l.FromPlace, i);
            Add(adjacency, l.ToPlace, i);
            Add(pairs, TaxiWaysKeys.PairKey(l.FromPlace, l.ToPlace), i);
        }

        return new TaxiWaysNetworkSnapshot
        {
            Version = version, BuiltAt = builtAt, Places = places, Links = links, Adjacency = adjacency, Pairs = pairs,
            Drivers = drivers, Routes = routes, PlaceGrid = placeGrid, CityGrid = atlasGrid, CitiesMissing = citiesMissing, ParentResolved = endCity != null,
        };
    }

    private static void Add<TKey>(Dictionary<TKey, List<int>> map, TKey key, int value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new();
        list.Add(value);
    }

    private static TripCityInfo? NearestAtlas(Dictionary<long, List<TripCityInfo>> grid, double lat, double lng, double meters)
    {
        TripCityInfo? best = null; var bestD = double.MaxValue;
        foreach (var cell in TaxiWaysGeo.CellsAround(lat, lng, meters))
        {
            if (!grid.TryGetValue(cell, out var list)) continue;
            foreach (var c in list)
            {
                var d = TaxiGeo.DistanceMeters(lat, lng, c.Latitude, c.Longitude);
                if (d <= meters && (d < bestD || (d == bestD && best != null && c.CityKey < best.CityKey))) { best = c; bestD = d; }
            }
        }
        return best;
    }

}

public static class TaxiWaysLabels
{
    public const string MyLocation = "My location", Pickup = "Pickup point", Drop = "Drop point", Stop = "Stop";

    // A place name is a label, never a blocker: a blank name falls back to a fixed label by the key and the end it sits at.
    public static string Fallback(string? key, bool start, bool end)
    {
        if (key != null && key.StartsWith("m:", StringComparison.Ordinal)) return MyLocation;
        return start ? Pickup : end ? Drop : Stop;
    }

    public static string Of(string? typed, string? key, bool start, bool end)
    {
        var name = TripTextSafety.Clean(typed, JourneyRules.NameMax);
        return name.Length > 0 ? name : Fallback(key, start, end);
    }
}

public static class TaxiWaysSearchEngine
{
    // One city for the pin: the single nearest Atlas city (within CityResolveMeters). Without an Atlas list (clusters only) the
    // nearest place within SamePlaceMeters.
    public static TaxiWaysAnchor Resolve(TaxiWaysNetworkSnapshot s, double lat, double lng, bool myLocation, TaxiWaysOptions o, string? fallbackName = null,
        CityPin? pin = null)
    {
        TaxiWaysPlace? place = null;
        if (s.CityGrid.Count > 0)
        {
            var found = pin is { Available: true } ? pin.City : NearestCity(s, lat, lng, o.CityResolveMeters);
            if (found is { } city)
            {
                var key = TaxiWaysKeys.PlaceKeyAtlas(city.CityKey);
                place = s.Places.TryGetValue(key, out var known) ? known
                    : new TaxiWaysPlace { Key = key, Name = city.Name, Lat = city.Latitude, Lng = city.Longitude, CityKey = city.CityKey };
            }
        }

        // No Atlas city for the pin (or no Atlas list): a route-end cluster place the pin sits on, else a virtual point.
        place ??= NearestPlace(s, lat, lng, o.SamePlaceMeters, _ => true);

        if (place != null) return AnchorOf(place);
        var vkey = TaxiWaysKeys.VirtualKey(lat, lng, myLocation);
        TaxiWaysKeys.TryParseVirtual(vkey, out var vLat, out var vLng, out _);
        return Virtual(vkey, vLat, vLng, myLocation, fallbackName);
    }

    // Same single-city rule for anything with its own coordinates (a stay, a taxi base): kept only when its nearest Atlas city
    // is the destination's city. No Atlas list or no resolved city = nothing is connected.
    public static List<T> InCity<T>(
        TaxiWaysNetworkSnapshot s, IEnumerable<T> items, Func<T, (double Lat, double Lng)?> point, long? cityKey, TaxiWaysOptions o)
    {
        var result = new List<T>();
        if (cityKey == null || s.CityGrid.Count == 0) return result;
        foreach (var item in items)
            if (point(item) is { } p && NearestCity(s, p.Lat, p.Lng, o.CityResolveMeters)?.CityKey == cityKey) result.Add(item);
        return result;
    }

    // The single nearest Atlas city to a point, within `meters`; ties by city key.
    public static TripCityInfo? NearestCity(TaxiWaysNetworkSnapshot s, double lat, double lng, double meters)
    {
        TripCityInfo? best = null; var bestD = double.MaxValue;
        foreach (var cell in TaxiWaysGeo.CellsAround(lat, lng, meters))
        {
            if (!s.CityGrid.TryGetValue(cell, out var list)) continue;
            foreach (var c in list)
            {
                var d = TaxiGeo.DistanceMeters(lat, lng, c.Latitude, c.Longitude);
                if (d <= meters && (d < bestD || (d == bestD && best != null && c.CityKey < best.CityKey))) { best = c; bestD = d; }
            }
        }
        return best;
    }

    // Rebuilds an anchor from a key of a plan or leg key; null when the key is a place no longer in the snapshot.
    public static TaxiWaysAnchor? AnchorFromKey(TaxiWaysNetworkSnapshot s, string key, TaxiWaysOptions o, bool isEnd = false, CityPin? pin = null)
    {
        if (TaxiWaysKeys.TryParsePinned(key, out var baseKey, out var pinLat, out var pinLng))
        {
            var pinned = Resolve(s, pinLat, pinLng, false, o, null, pin);
            if (pinned.Key == baseKey) return pinned;
            key = baseKey;
        }
        if (s.Places.TryGetValue(key, out var place)) return AnchorOf(place);
        if (!TaxiWaysKeys.TryParseVirtual(key, out var lat, out var lng, out var my)) return null;
        return Virtual(key, lat, lng, my, TaxiWaysLabels.Fallback(key, !isEnd, isEnd));
    }

    public static TaxiWaysAnchor AnchorOf(TaxiWaysPlace place) =>
        new() { Key = place.Key, Name = place.Name, Lat = place.Lat, Lng = place.Lng, Place = place };

    public static TaxiWaysPlace? NearestPlace(TaxiWaysNetworkSnapshot s, double lat, double lng, double meters, Func<TaxiWaysPlace, bool> filter)
    {
        TaxiWaysPlace? best = null; var bestD = double.MaxValue;
        foreach (var cell in TaxiWaysGeo.CellsAround(lat, lng, meters))
        {
            if (!s.PlaceGrid.TryGetValue(cell, out var keys)) continue;
            foreach (var k in keys)
            {
                var p = s.Places[k];
                var d = TaxiGeo.DistanceMeters(lat, lng, p.Lat, p.Lng);
                if (d <= meters && (d < bestD || (d == bestD && best != null && string.CompareOrdinal(p.Key, best.Key) < 0)) && filter(p))
                {
                    best = p; bestD = d;
                }
            }
        }
        return best;
    }

    private static TaxiWaysAnchor Virtual(string key, double lat, double lng, bool myLocation, string? name) =>
        new TaxiWaysAnchor { Key = key, Name = string.IsNullOrWhiteSpace(name) ? TaxiWaysLabels.Fallback(key, true, false) : name, Lat = lat, Lng = lng, MyLocation = myLocation };

    // Links a rides a -> b: the route runs from a to b (FromPlace is the earlier stop), or it is a round trip.
    public static IEnumerable<TaxiWaysLink> LinksBetween(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a, TaxiWaysAnchor b) =>
        UndirectedLinksBetween(s, a, b).Where(l => RidesFrom(l, a.Key));

    public static bool RidesFrom(TaxiWaysLink l, string fromKey) =>
        l.FromPlace == fromKey || l.TripType != TaxiTripTypes.OneWay;

    // Only routes between the two resolved places; a virtual point (no city) is no route end.
    private static IEnumerable<TaxiWaysLink> UndirectedLinksBetween(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a, TaxiWaysAnchor b) =>
        a.Key == b.Key || !a.Resolved || !b.Resolved ? [] : s.LinksBetweenPlaces(a.Key, b.Key);

    public static IEnumerable<string> Neighbours(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a) =>
        (a.Resolved ? s.LinksAt(a.Key) : []).Select(l => l.OtherEnd(a.Key)).Distinct(StringComparer.Ordinal);

    // One row per taxi on the stretch a -> b, ranked. excludeRoute: the previous leg's route is never split into a second car.
    // Only the taxis whose route links the traveller's resolved place to the destination's resolved place (a route end already
    // serves the places within SamePlaceMeters of it). There is no radius sweep.
    public static List<TaxiWaysCandidate> Candidates(
        TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a, TaxiWaysAnchor b, int people, TaxiWaysOptions o,
        bool basedHereFirst = false, Guid? excludeRoute = null)
    {
        var comparer = TaxiWaysRanking.Compare(people, basedHereFirst);
        var best = new Dictionary<Guid, TaxiWaysCandidate>();
        foreach (var link in LinksBetween(s, a, b))
        {
            if (UsesRoute(link, excludeRoute) || !s.Drivers.TryGetValue(link.TaxiId, out var driver)) continue;
            var basedHere = driver.BaseLat.HasValue && driver.BaseLng.HasValue
                && TaxiGeo.DistanceMeters(a.Lat, a.Lng, driver.BaseLat.Value, driver.BaseLng.Value) <= o.SamePlaceMeters;
            var candidate = new TaxiWaysCandidate(driver, link, link.FromPlace != a.Key, basedHere);
            if (!best.TryGetValue(link.TaxiId, out var current) || comparer.Compare(candidate, current) < 0)
                best[link.TaxiId] = candidate;
        }
        // Only when no driver covers the stretch on his own route: a driver whose routes chain through a place (a to x, x to b)
        // is one car for the whole stretch, fares added.
        foreach (var relay in best.Count > 0 ? Enumerable.Empty<TaxiWaysLink>() : RelayLinks(s, a, b, o).Where(l => !UsesRoute(l, excludeRoute)))
        {
            if (!s.Drivers.TryGetValue(relay.TaxiId, out var driver)) continue;
            var basedHere = driver.BaseLat.HasValue && driver.BaseLng.HasValue
                && TaxiGeo.DistanceMeters(a.Lat, a.Lng, driver.BaseLat.Value, driver.BaseLng.Value) <= o.SamePlaceMeters;
            var candidate = new TaxiWaysCandidate(driver, relay, false, basedHere);
            if (!best.TryGetValue(relay.TaxiId, out var current) || relay.Fare < current.Link.Fare) best[relay.TaxiId] = candidate;
        }
        var list = best.Values.ToList();
        list.Sort(comparer);
        return list;
    }

    private static bool UsesRoute(TaxiWaysLink l, Guid? route) =>
        route is { } r && (l.RouteId == r || l.Relay.Any(p => p.RouteId == r));

    // One link per driver whose two routes meet at a third place x: a to x on one route, x to b on another. Both stretches are
    // ridden in their route's direction, and x is nearer the destination than the start (never a backward positioning leg).
    // The cheapest pair wins, ties by route ids, so the shown route never depends on storage order.
    private static IEnumerable<TaxiWaysLink> RelayLinks(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a, TaxiWaysAnchor b, TaxiWaysOptions o)
    {
        if (a.Key == b.Key) yield break;
        var straight = TaxiGeo.DistanceMeters(a.Lat, a.Lng, b.Lat, b.Lng);
        if (!a.Resolved || !b.Resolved) yield break;
        var firsts = s.LinksAt(a.Key).Where(l => l.Touches(a.Key) && RidesFrom(l, a.Key)).ToList();
        var byTaxi = new Dictionary<Guid, (TaxiWaysLink Link, TaxiWaysLink First, TaxiWaysLink Second, string Via)>();
        foreach (var l1 in firsts)
        {
            var x = l1.OtherEnd(a.Key);
            if (x == a.Key || x == b.Key) continue;
            if (!s.Places.TryGetValue(x, out var xp)) continue;
            var toX = TaxiGeo.DistanceMeters(a.Lat, a.Lng, xp.Lat, xp.Lng);
            var left = TaxiGeo.DistanceMeters(xp.Lat, xp.Lng, b.Lat, b.Lng);
            if (left >= straight || toX + left > o.DetourFactor * straight) continue;
            foreach (var l2 in s.LinksBetweenPlaces(x, b.Key))
            {
                if (l2.TaxiId != l1.TaxiId || l2.RouteId == l1.RouteId || !RidesFrom(l2, x)) continue;
                var fare = l1.Fare + l2.Fare;
                var order = l1.RouteId.ToString("N") + l2.RouteId.ToString("N");
                if (byTaxi.TryGetValue(l1.TaxiId, out var held)
                    && (held.Link.Fare < fare || (held.Link.Fare == fare && string.CompareOrdinal(held.Via, order) <= 0))) continue;
                byTaxi[l1.TaxiId] = (new TaxiWaysLink
                {
                    RouteId = l1.RouteId, TaxiId = l1.TaxiId, FromPlace = a.Key, ToPlace = b.Key, Fare = fare,
                    TripType = l1.TripType == TaxiTripTypes.OneWay || l2.TripType == TaxiTripTypes.OneWay ? TaxiTripTypes.OneWay : l1.TripType,
                    Via = [x], Relay = [l1, l2],
                }, l1, l2, order);
            }
        }
        foreach (var link in byTaxi.OrderBy(e => e.Key).Select(e => e.Value.Link)) yield return link;
    }

    public static TaxiWaysStop StopOf(TaxiWaysAnchor a) => new(a.Key, a.Name, a.Lat, a.Lng);

    // Legs over an ordered list of anchors; null when any stretch has no driver left. A driver who serves consecutive
    // stretches is one car: those stretches merge into one leg (fares added) and the change place leaves the plan key.
    public static TaxiWaysPlan? BuildPlan(TaxiWaysNetworkSnapshot s, IReadOnlyList<TaxiWaysAnchor> stops, int people, TaxiWaysOptions o)
    {
        var legs = new List<TaxiWaysLegResult>();
        var starts = new List<TaxiWaysAnchor>();
        for (var i = 0; i < stops.Count - 1; i++)
        {
            var a = stops[i]; var b = stops[i + 1];
            var previousRoute = legs.Count > 0 ? legs[^1].Top.Link.RouteId : (Guid?)null;
            var leg = BuildLeg(s, a, b, legs.Count + 1, people, o, basedHereFirst: legs.Count == 0, excludeRoute: previousRoute);
            if (leg == null) return null;
            while (legs.Count > 0 && legs[^1].Top.Driver.TaxiId == leg.Top.Driver.TaxiId)
            {
                var start = starts[^1];
                var before = legs.Count > 1 ? legs[^2].Top.Link.RouteId : (Guid?)null;
                var merged = BuildLeg(s, start, b, legs.Count, people, o, basedHereFirst: legs.Count == 1, excludeRoute: before);
                if (merged == null) break;
                legs.RemoveAt(legs.Count - 1);
                starts.RemoveAt(starts.Count - 1);
                a = start;
                leg = merged;
            }
            legs.Add(leg);
            starts.Add(a);
        }
        var keys = starts.Select(x => x.Key).Append(stops[^1].Key).ToList();
        return new TaxiWaysPlan { PlanKey = TaxiWaysKeys.PlanKey(keys), Legs = legs };
    }

    // One stretch a -> b: every taxi on it ranked and the group's seat cover; null = nobody.
    public static TaxiWaysLegResult? BuildLeg(
        TaxiWaysNetworkSnapshot s, TaxiWaysAnchor a, TaxiWaysAnchor b, int index, int people, TaxiWaysOptions o,
        bool basedHereFirst, Guid? excludeRoute)
    {
        var drivers = Candidates(s, a, b, people, o, basedHereFirst, excludeRoute);
        if (drivers.Count == 0) return null;
        return new TaxiWaysLegResult
        {
            Index = index, LegKey = TaxiWaysKeys.LegKey(a.Key, b.Key), From = StopOf(a), To = StopOf(b), Drivers = drivers,
            People = people, CoverPool = o.DetailDriversPerLeg,
        };
    }

    public static TaxiWaysSearchResult Search(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor from, TaxiWaysAnchor to, int people, TaxiWaysOptions o)
    {
        var result = new TaxiWaysSearchResult { From = from, To = to };
        if (from.Key == to.Key) return result;

        result.AllTheWay.AddRange(Candidates(s, from, to, people, o, basedHereFirst: true));

        // A chain of cars only when no single driver covers the trip.
        var (plans, relaxed) = result.AllTheWay.Count > 0
            ? (new List<TaxiWaysPlan>(), 0)
            : TaxiWaysChainSearch.Plans(s, from, to, people, o);
        result.Plans.AddRange(plans);
        if (DirectCoverPlan(s, from, to, result.AllTheWay, people, o) is { } direct)
        {
            // One stretch, no change: a chain that costs as much or more gives way (TaxiWaysChainSearch.Front).
            result.Plans.RemoveAll(p => direct.Total <= p.Total);
            result.Plans.Insert(0, direct);
            var max = Math.Max(1, o.MaxPlans);
            if (result.Plans.Count > max) result.Plans.RemoveRange(max, result.Plans.Count - max);
        }
        result.Expansions = relaxed;
        return result;
    }

    // All the way with several drivers' cars (plan key p1~from~to, one leg): kept only when the least-cost seat cover uses two
    // or more distinct cars and is cheaper than every single driver bringing his own cars for the whole group.
    public static TaxiWaysPlan? DirectCoverPlan(
        TaxiWaysNetworkSnapshot s, TaxiWaysAnchor from, TaxiWaysAnchor to, IReadOnlyList<TaxiWaysCandidate> allTheWay, int people,
        TaxiWaysOptions o)
    {
        if (allTheWay.Count < 2 || people <= 1) return null;
        var plan = BuildPlan(s, [from, to], people, o);
        if (plan == null || plan.Legs.Count != 1) return null;
        var cover = plan.Legs[0].Cover;
        if (!cover.Covered || cover.Chosen.Count < 2) return null;
        var single = allTheWay.Min(c => (long)c.Link.Fare * TaxiWaysRanking.CarsNeeded(people, c.Driver.Seats));
        return cover.Fare < single ? plan : null;
    }


    // Places from which `to` is reachable in at most maxCars legs (reverse BFS), for "Reach X by train or bus".
    public static TaxiWaysPlace? NearestReachingPlace(TaxiWaysNetworkSnapshot s, TaxiWaysAnchor from, TaxiWaysAnchor to, TaxiWaysOptions o)
    {
        var reach = new HashSet<string>(StringComparer.Ordinal);
        var frontier = Neighbours(s, to).ToList();
        var budget = o.MaxExpansions;
        for (var depth = 0; depth < o.MaxCars && frontier.Count > 0 && budget > 0; depth++)
        {
            var next = new List<string>();
            foreach (var k in frontier)
            {
                if (--budget < 0) break;
                if (k == to.Key || !reach.Add(k)) continue;
                if (depth + 1 < o.MaxCars) next.AddRange(s.LinksAt(k).Select(l => l.OtherEnd(k)));
            }
            frontier = next;
        }
        reach.Remove(from.Key);
        TaxiWaysPlace? best = null; var bestD = double.MaxValue;
        foreach (var key in reach)
        {
            if (!s.Places.TryGetValue(key, out var p)) continue;
            var d = TaxiGeo.DistanceMeters(from.Lat, from.Lng, p.Lat, p.Lng);
            if (d <= o.ReachMaxKm * 1000 && (d < bestD || (d == bestD && best != null && string.CompareOrdinal(p.Key, best.Key) < 0)))
            {
                best = p; bestD = d;
            }
        }
        return best;
    }
}
