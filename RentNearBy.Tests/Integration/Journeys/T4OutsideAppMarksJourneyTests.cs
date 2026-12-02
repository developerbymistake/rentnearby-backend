using Microsoft.EntityFrameworkCore;
using RentNearBy.Tests.Data;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration.Journeys;

// T4: everything is arranged outside the app: marks only, nothing is asked, nobody is told.
public class T4OutsideAppMarksJourneyTests(TestDatabase db) : IntegrationTestBase(db)
{
}
