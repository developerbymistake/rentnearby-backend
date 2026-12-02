using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// T3: a traveller books a local taxi by phone ("I booked") and arranges his own stay; the trip is ready, not complete.
public class T3OwnCarTaxiBookedJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{

}
