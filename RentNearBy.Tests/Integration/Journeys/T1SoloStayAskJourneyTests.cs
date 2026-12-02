using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// T1: a solo traveller asks one stay, the host offers, the traveller accepts; the other rows are his own marks.
public class T1SoloStayAskJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
}
