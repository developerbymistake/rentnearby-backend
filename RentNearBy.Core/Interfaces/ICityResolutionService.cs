using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Interfaces;

public interface ICityResolutionService
{
    // Resolved: the city comes from the reverse-geocoded place name, not the nearest-row fallback.
    Task<(string? Address, City? City, bool Resolved)> ResolveAddressAndCityAsync(
        District district, List<City> existingCities, City? existingNearestCity, double lat, double lng);
}
