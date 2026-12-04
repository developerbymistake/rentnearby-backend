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
    // Every category of the city's whole list, in list order (a later page may hold the only spot of one).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Categories { get; set; }
}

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

public class TripCitySupplyDto
{
    public Guid? DistrictId { get; set; }
    public int Stays { get; set; }
    public int Drivers { get; set; }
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
