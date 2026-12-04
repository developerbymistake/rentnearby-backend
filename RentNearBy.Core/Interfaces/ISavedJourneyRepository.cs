using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Interfaces;

public sealed record JourneyTaxiInfo(
    Guid Id, Guid UserId, string DriverName, string? VehicleTypeName, short? Seats, string? PlateDisplay, string? CityName,
    string TripReplyLabel, string? Phone, string? WhatsApp, bool IsPublic);

// A taxi route matches a leg only by its two end cities (city to city); Partial stays false (column kept on saved legs).
public sealed record JourneyLegMatch(Guid TaxiId, Guid RouteId, int Fare, bool Partial = false);

public interface ISavedJourneyRepository
{
    Task<SavedJourney?> GetOwnedAsync(Guid id, Guid userId, bool tracked);

    // Direct match first, else a route whose road line passes near both ends. Null = not on this leg or not public.
    Task<JourneyLegMatch?> FindOnLegAsync(Guid taxiId, double fromLat, double fromLng, double toLat, double toLng);

    Task UnlinkTripAsync(Guid tripId);
}
