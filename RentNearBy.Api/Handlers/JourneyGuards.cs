using RentNearBy.Core.Models;

namespace RentNearBy.Api.Handlers;

// Pure decisions of the journey ask and trip lead handlers (testable without a database).
public static class JourneyGuards
{
    // m2: three open leads per leg on every ask path.
    public static bool LegHasRoom(int openOnLeg, int pendingOnLeg) => openOnLeg + pendingOnLeg < JourneyRules.MaxAskPerLeg;

    // m2: a trip-less ask keeps the journey's own date.
    public static bool AskDateMatches(DateOnly journeyDate, DateOnly requestDate) => journeyDate == requestDate;

    // m17: a lead past its expiry takes no fare, new or edited.
    public static bool FareAllowed(string status, DateTime expiresAt, DateTime nowUtc)
        => (status == TripEnquiryStatuses.Asked || status == TripEnquiryStatuses.FareSent) && expiresAt > nowUtc;
}
