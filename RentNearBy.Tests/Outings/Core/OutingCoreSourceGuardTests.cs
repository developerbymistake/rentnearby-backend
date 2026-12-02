using System.Text.RegularExpressions;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Core;

// Source guards of lane BE-1: one writer of MemberCount, no planner left, the nearest-city point never in a query string,
// no reference to the old slot counter or the old public post reader.
public class OutingCoreSourceGuardTests
{
    private static IEnumerable<(string Path, string Text)> Services()
        => OutingModel.Sources("RentNearBy.Infrastructure", "Services").Concat(OutingModel.Sources("RentNearBy.Api", "Handlers"));

    [Fact]
    public void Only_OutingSeats_writes_MemberCount()
    {
        var write = new Regex("\"MemberCount\"\\s*=\\s*(t\\.)?\"?MemberCount", RegexOptions.IgnoreCase);
        foreach (var (path, text) in Services())
        {
            if (path.EndsWith("OutingSeats.cs", StringComparison.Ordinal)) continue;
            Assert.False(write.IsMatch(text), $"{path}: writes MemberCount");
        }
    }

    [Theory]
    [InlineData("TripPlannerService.cs")]
    [InlineData("ITripPlannerService.cs")]
    [InlineData("TripRoadCache.cs")]
    [InlineData("ITripRoadCache.cs")]
    [InlineData("DaySplitter.cs")]
    [InlineData("DaySplit.cs")]
    [InlineData("PlanTripRequestValidator.cs")]
    [InlineData("SpotMinutesRequestValidator.cs")]
    [InlineData("PublicTripDtos.cs")]
    [InlineData("PostNotifier.cs")]
    [InlineData("TripStepModels.cs")]
    public void Planner_and_post_files_are_gone(string file)
    {
        var all = OutingModel.Sources("RentNearBy.Infrastructure").Concat(OutingModel.Sources("RentNearBy.Core"))
            .Concat(OutingModel.Sources("RentNearBy.Api"));
        Assert.DoesNotContain(all, f => Path.GetFileName(f.Path) == file);
    }

    [Fact]
    public void Trip_routes_have_no_planner_no_invite_and_a_POST_nearest()
    {
        var routes = OutingModel.Sources("RentNearBy.Api", "Endpoints").Single(f => f.Path.EndsWith("TripEndpoints.cs", StringComparison.Ordinal)).Text;
        Assert.DoesNotContain("\"/plan\"", routes);
        Assert.DoesNotContain("spots/minutes", routes);
        Assert.DoesNotContain("/invite\"", routes);
        Assert.DoesNotContain("MapGet(\"/cities/nearest\"", routes);
        Assert.Contains("MapPost(\"/cities/nearest\"", routes);
        Assert.Contains("MapPost(\"/places/resolve\"", routes);
        Assert.Contains("MapGet(\"/locked\"", routes);
        Assert.Contains("MapGet(\"/mine\"", routes);
    }

    [Theory]
    [InlineData("TripSlots")]
    [InlineData("PublicTripReader")]
    [InlineData("PlanJson")]
    [InlineData("AcceptedFollow")]
    public void Lane_files_never_name_removed_things(string removed)
    {
        string[] lane =
        [
            "OutingService.cs", "OutingReader.cs", "OutingAccess.cs", "OutingSeats.cs", "OutingPlacesService.cs", "OutingPlacesReader.cs",
            "EventCityRule.cs", "OutingPlaceRef.cs", "PhotonPlaceVerifier.cs", "TripItemHandlers.cs", "TripPlacesHandlers.cs",
            "TripPlaceRefHandlers.cs", "SeekerFeedReader.cs", "NearbyDigestJob.cs", "TripTimerService.cs", "TripCompactionRule.cs",
        ];
        foreach (var (path, text) in Services().Where(f => lane.Contains(Path.GetFileName(f.Path))))
            Assert.False(text.Contains(removed, StringComparison.Ordinal), $"{path}: {removed}");
    }

    // The point of POST /trips/cities/nearest and of an event create is never logged.
    [Fact]
    public void No_point_or_text_in_a_log_line_of_the_outing_services()
    {
        var log = new Regex(@"Log(Information|Warning|Error|Debug)\([^;]*\b(Latitude|Longitude|lat|lng|Title|About|Name|PlaceRef)\b[^;]*\);");
        foreach (var (path, text) in OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Outings")
                     .Where(f => Path.GetFileName(f.Path) is "OutingService.cs" or "OutingPlacesService.cs" or "PhotonPlaceVerifier.cs" or "OutingPlaceRef.cs"))
            Assert.False(log.IsMatch(text), $"{path}: logs a point or a text");
    }

    [Fact]
    public void Completion_sweep_is_one_bounded_statement_that_never_locks_or_unlocks()
    {
        var sql = OutingCompletionSweep.BatchSql;
        Assert.Contains("FOR NO KEY UPDATE SKIP LOCKED", sql);
        Assert.Contains("LIMIT @take", sql);
        Assert.Contains("ORDER BY x.\"EndsAt\"", sql);
        Assert.Contains("\"TripJoinRequests\"", sql);
        Assert.DoesNotContain("LockedAt\" =", sql);
        Assert.Equal(200, OutingCompletionSweep.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(10), OutingCompletionSweep.Every);
    }

    // V2-SUB-10: the lock reason has ONE rule (OutingLockRules.ReasonOf over the plan state), never "IsPlus ? overLimit : plan".
    [Fact]
    public void Lock_reason_comes_only_from_OutingLockRules()
    {
        var files = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Outings")
            .Where(f => Path.GetFileName(f.Path) is "OutingService.cs" or "OutingPlacesService.cs" or "OutingReader.cs" or "OutingJoinService.cs").ToList();
        Assert.Equal(4, files.Count);
        foreach (var (path, text) in files)
        {
            Assert.DoesNotContain("OutingLockReasons.OverLimit", text);
            Assert.DoesNotContain("OutingLockReasons.Plan", text);
            Assert.DoesNotContain("MePlus", text);
        }
    }
}
