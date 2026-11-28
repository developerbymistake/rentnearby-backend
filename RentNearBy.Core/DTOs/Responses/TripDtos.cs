using System.Text.Json;
using RentNearBy.Core.Models;

namespace RentNearBy.Core.DTOs.Responses;

public class TripSpotDto
{
    public string Id { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string Category { get; set; } = string.Empty;
    public string? Area { get; set; }
    public string[] AltNames { get; set; } = [];
    public int VisitMinutes { get; set; }
    public bool IsFeatured { get; set; }
    public int Rank { get; set; }
    public string? ImageUrl { get; set; }
    // Cover first; the cover is also ImageUrl.
    public List<string> Images { get; set; } = new();
    public int GalleryCount { get; set; }
    // Read from Atlas; null in the cache and list pages, set only by the detail answer.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Gallery { get; set; }
}

public class TripSpotDetailDto : TripSpotDto
{
    public long CityKey { get; set; }
    public DateTime? GeneratedAt { get; set; }

    public static TripSpotDetailDto From(TripSpotDto spot, List<string> gallery, long cityKey, DateTime? generatedAt) => new()
    {
        Id = spot.Id,
        Source = spot.Source,
        Name = spot.Name,
        DisplayName = spot.DisplayName,
        Description = spot.Description,
        Latitude = spot.Latitude,
        Longitude = spot.Longitude,
        Category = spot.Category,
        Area = spot.Area,
        AltNames = [.. spot.AltNames ?? []],
        VisitMinutes = spot.VisitMinutes,
        IsFeatured = spot.IsFeatured,
        Rank = spot.Rank,
        ImageUrl = spot.ImageUrl,
        Images = [.. spot.Images ?? []],
        GalleryCount = gallery.Count,
        Gallery = [.. gallery],
        CityKey = cityKey,
        GeneratedAt = generatedAt,
    };
}

public class TripSpotsPageDto
{
    public List<TripSpotDto> Items { get; set; } = new();
    public bool HasMore { get; set; }
    public string? NextCursor { get; set; }
    public string Status { get; set; } = TripSpotStatuses.NotReady;
    public string CityName { get; set; } = string.Empty;
    public long CityKey { get; set; }
    public int Total { get; set; }
    public DateTime? GeneratedAt { get; set; }
}

public class SpotMinutesDto
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Ids { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int?[][]? Minutes { get; set; }
    public bool Available { get; set; }
}

public class TripPlanResultDto
{
    public List<TripPlanDayDto> Days { get; set; } = new();
    public double? CentreLatitude { get; set; }
    public double? CentreLongitude { get; set; }
    public List<TripWarningDto> Warnings { get; set; } = new();
    public bool OsrmAvailable { get; set; }
    public int DayLimitMinutes { get; set; }
}

public class TripPlanDayDto
{
    public int Day { get; set; }
    public List<string> SpotIds { get; set; } = new();
    public int VisitMinutes { get; set; }
    public int DriveMinutes { get; set; }
    public int TotalMinutes { get; set; }
    public double Km { get; set; }
    public bool OverLimit { get; set; }
    public bool IsEstimate { get; set; }
    public List<TripLegDto> Legs { get; set; } = new();
    // GeoJSON LineString {type, coordinates[[lon,lat],...]} or null.
    public JsonElement? RouteGeoJson { get; set; }
}

public class TripLegDto
{
    public string FromId { get; set; } = string.Empty;
    public string ToId { get; set; } = string.Empty;
    public int Minutes { get; set; }
    public double Km { get; set; }
    public bool IsEstimate { get; set; }
}

public class TripWarningDto
{
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? SpotId { get; set; }
    public int? Day { get; set; }
}

public class TripDto
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public bool NameChosen { get; set; }
    public string Status { get; set; } = TripStatuses.Draft;
    public long CityKey { get; set; }
    public string CityName { get; set; } = string.Empty;
    public double CityLatitude { get; set; }
    public double CityLongitude { get; set; }
    public Guid? DistrictId { get; set; }
    public int LegCount { get; set; } = 1;
    // Ordered city names; CityName stays the first one.
    public List<string> LegCities { get; set; } = new();
    public int DayCount { get; set; }
    public int SpotCount { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public TripPlan Plan { get; set; } = new();
    // Newest first; filled by GET /trips/{id} only.
    public List<TripEnquiryDto> Enquiries { get; set; } = new();
    // The caller's live journeys linked to this trip (at most two); role null = linked but no step uses it.
    public List<TripJourneyDto> Journeys { get; set; } = new();
    public string BookingState { get; set; } = TripBookingStates.Draft;
    // The Make it easy rows and their counts (TripEasyRows).
    public TripProgress Progress { get; set; } = new();
    // Contract section 4: always present; taxiRequest null only when the trip never had a taxi request.
    public RentNearBy.Core.DTOs.TaxiRequests.TripPlanLockDto PlanLock { get; set; } = new();
    public RentNearBy.Core.DTOs.TaxiRequests.TripTaxiRequestRefDto? TaxiRequest { get; set; }
    // Owner answers only (GET /trips/{id}, create, plan save, complete-plan; ITripSharingHooks); null elsewhere.
    public RentNearBy.Core.DTOs.Buddy.TripSharingBlockDto? Sharing { get; set; }
    // PLAN_STATES_SOCIAL 3: kept read-only after Plus ended (beyond the Free active-trips limit).
    public bool InactiveByPlan { get; set; }
    // Bakhli social: the trip is a LIVE public post now (public, Draft/Planned, not started, inside its window), so the owner
    // overview shows "posted" instead of "Post to find buddies". An expired window reads false (post it again).
    public bool IsPublic { get; set; }
    // PostUnlocksAt: always null since the post lock was removed (owner 2026-11-28, I-3); kept for old builds.
    // DeleteNeedsAlone: always true: Delete needs every other traveller removed first (every trip, over or not;
    // Sharing.viewerCount = how many; 409 RemoveMembersFirst {count} otherwise).
    public DateTime? PostUnlocksAt { get; set; }
    public bool DeleteNeedsAlone { get; set; }
    public DateTime? MutedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    // Trip compaction (CONTRACT.md): always present. Archived = the plan was removed 90 days after the end; Plan is then the
    // empty default plan, Summary carries what is kept and LegCities come from Summary.Cities.
    public bool Archived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public TripArchiveSummary? Summary { get; set; }
}

// A saved journey as the trip shows it (Getting there / Coming back).
public class TripJourneyDto
{
    public Guid Id { get; set; }
    public string? Role { get; set; }
    public string FromName { get; set; } = string.Empty;
    public double FromLat { get; set; }
    public double FromLng { get; set; }
    public string ToName { get; set; } = string.Empty;
    public double ToLat { get; set; }
    public double ToLng { get; set; }
    public DateOnly Date { get; set; }
    public DateOnly? ExpectedDate { get; set; }
    public bool DateChanged { get; set; }
    public bool StartChanged { get; set; }
    public int People { get; set; }
    public int Cars { get; set; }
    public string Status { get; set; } = string.Empty;
    public int? ListedTotal { get; set; }
    public bool AnyAsked { get; set; }
    public DateTime? LastRefreshedAt { get; set; }
    public List<TripJourneyLegDto> Legs { get; set; } = new();
    // LegIndex and TravelDay for segments only (the city leg travelled to and its first day); TravelState for every role.
    public int? LegIndex { get; set; }
    public int? TravelDay { get; set; }
    public string? TravelState { get; set; }
}

public class TripJourneyLegDto
{
    public int LegIndex { get; set; }
    public string FromName { get; set; } = string.Empty;
    public string ToName { get; set; } = string.Empty;
    public string? MeetingPlace { get; set; }
    // The whole stretch: listed fare x CarsNeeded.
    public int? ListedFare { get; set; }
    public int CarsNeeded { get; set; } = 1;
    public bool Partial { get; set; }
    public bool DriverAvailable { get; set; }
    public string LastKnownStatus { get; set; } = "Unknown";
    public Guid? LastEnquiryId { get; set; }
    public int? LastQuotedFare { get; set; }
    public Guid TaxiId { get; set; }
    public string DriverName { get; set; } = string.Empty;
    public string? VehicleTypeName { get; set; }
    public short? Seats { get; set; }
    public string? PlateDisplay { get; set; }
    // Only while the driver is still public.
    public string? Phone { get; set; }
    public string? WhatsApp { get; set; }
    public Guid? BackupTaxiId { get; set; }
    public string? BackupName { get; set; }
}

public class TripSummaryDto
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = TripStatuses.Draft;
    public string CityName { get; set; } = string.Empty;
    public int LegCount { get; set; } = 1;
    public List<string> LegCities { get; set; } = new();
    public int DayCount { get; set; }
    public int SpotCount { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int? Adults { get; set; }
    public int? Kids { get; set; }
    // Category of the first spot, for the card icon.
    public string Category { get; set; } = "attraction";
    public string BookingState { get; set; } = TripBookingStates.Draft;
    public TripProgress Progress { get; set; } = new();
    public int AgreedTotal { get; set; }
    public bool InactiveByPlan { get; set; }
    // PostUnlocksAt always null (no post lock any more); DeleteNeedsAlone as on TripDto.
    public DateTime? PostUnlocksAt { get; set; }
    public bool DeleteNeedsAlone { get; set; }
    public DateTime? MutedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    // Trip compaction: always present; no summary object in the list (pages stay small), LegCities come from the summary.
    public bool Archived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    // My Trips card: a live public post (the public feed predicate), joined members (owner not counted), first three of them.
    public bool IsPublicPost { get; set; }
    public int JoinedCount { get; set; }
    public List<RentNearBy.Core.DTOs.Buddy.TravellerChipDto> JoinedPeople { get; set; } = new();
}

public class TripCitySupplyDto
{
    public Guid? DistrictId { get; set; }
    public int Stays { get; set; }
    public int Drivers { get; set; }
}

public class TripNearestCityDto
{
    public bool Available { get; set; }
    public long? CityKey { get; set; }
    public string? Name { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public bool WithinGuard { get; set; }
}

public class TripListDto
{
    public List<TripSummaryDto> Items { get; set; } = new();
    public bool HasMore { get; set; }
    public TripListCountsDto Counts { get; set; } = new();
}

public class TripCityDto
{
    public long CityKey { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DistrictName { get; set; } = string.Empty;
    public string StateName { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? ImageUrl { get; set; }
    public string? CoverUrl { get; set; }
    public bool IsPopularDestination { get; set; }
    public string Status { get; set; } = TripSpotStatuses.NotReady;
    public int SpotCount { get; set; }
}

public class TripCityPageDto
{
    public List<TripCityDto> Items { get; set; } = new();
    public bool HasMore { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public string Version { get; set; } = string.Empty;
    public int Count { get; set; }
    public bool Stale { get; set; }
}

public class TripCityVersionDto
{
    public string Version { get; set; } = string.Empty;
    public int Count { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool Stale { get; set; }
    public List<TripMapPackInfoDto> Packs { get; set; } = new();
    public bool MapDiscovery { get; set; }
    // False = the server does not know the pack list yet; the app keeps its stored packs.
    public bool PacksKnown { get; set; }
}
