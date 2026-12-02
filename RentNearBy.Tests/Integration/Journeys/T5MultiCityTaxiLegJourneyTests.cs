using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// T5: two cities. The same driver can lead in each city (one open row per driver per city) and a stay ask can cover part of a leg.
public class T5MultiCityTaxiLegJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{


}
