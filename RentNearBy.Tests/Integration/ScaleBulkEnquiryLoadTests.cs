using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration.Journeys;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Integration;

// Opt-in load run on a real PostgreSQL (RENTNEARBY_TEST_DB): every virtual user sends one bulk enquiry of 3 stays at the same time.
// Sizes: RNB_SCALE_USERS (default 10000), RNB_SCALE_HOSTS (default 300), budget RNB_SCALE_P95_MS (default 500). See SCALE_RUNBOOK.md.
public class ScaleBulkEnquiryLoadTests(TestDatabase db, ITestOutputHelper output) : IntegrationTestBase(db)
{
    private const int RecipientsPerRequest = 3;
    private const int SetupParallelism = 16;


    private static Task ForEachBoundedAsync(int count, Func<int, Task> work)
        => Parallel.ForEachAsync(Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = SetupParallelism }, async (i, _) => await work(i));
}
