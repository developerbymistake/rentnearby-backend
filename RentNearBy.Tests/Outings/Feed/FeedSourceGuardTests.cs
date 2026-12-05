using System.Text.RegularExpressions;

namespace RentNearBy.Tests.Outings.Feed;

// Lane BE-2 rules in the source: no card cache and no bump calls, no text search, no old post reader or post service, the
// hide code moved out of PublicTripService, logs carry ids only, every Redis write of the feed goes through the store.
public class FeedSourceGuardTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Xunit.Sdk.XunitException("RentNearBy.sln not found");
    }

    private static readonly string[] LaneFiles =
    [
        "RentNearBy.Infrastructure/Services/Outings/OutingFeedReader.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingFeedCache.cs",
        "RentNearBy.Infrastructure/Services/Outings/FeedMerge.cs",
        "RentNearBy.Infrastructure/Services/Outings/DestinationCounts.cs",
        "RentNearBy.Infrastructure/Services/Outings/OwnDistrictResolver.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingHideService.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingMetrics.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingSeatAuditJob.cs",
        "RentNearBy.Infrastructure/Services/Social/SocialReportService.cs",
        "RentNearBy.Api/Handlers/Trips/TripFeedHandlers.cs",
        "RentNearBy.Api/Handlers/Trips/OutingEtag.cs",
        "RentNearBy.Api/Handlers/Trips/OutingHealthHandler.cs",
        "RentNearBy.Api/Handlers/Social/SocialAdminHandlers.cs",
        "RentNearBy.Api/Endpoints/TripFeedEndpoints.cs",
        "RentNearBy.Api/Endpoints/SocialAdminEndpoints.cs",
        "RentNearBy.Api/Extensions/OutingOpsExtensions.cs",
    ];

    private static string Src(string relative) => File.ReadAllText(Path.Combine(Root(), relative.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void The_old_reader_file_is_gone()
        => Assert.False(File.Exists(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "Social", "PublicTripReader.cs")));

    [Fact]
    public void Lane_files_never_name_the_old_post_reader_service_or_columns()
    {
        foreach (var file in LaneFiles)
        {
            var src = Src(file);
            foreach (var word in new[] { "PublicTripReader", "PublicTripService", "IsPublic\"", "PostCityNames", "PublishedAt", "Follows" })
                Assert.False(src.Contains(word, StringComparison.Ordinal), $"{file} names {word}");
        }
    }

    [Fact]
    public void No_card_cache_and_no_bump_calls()
    {
        foreach (var file in LaneFiles)
        {
            var src = Src(file);
            Assert.DoesNotContain("\"pc:", src);
            Assert.False(Regex.IsMatch(src, @"\bBump\w*Async\b"), $"{file} has a bump call");
        }
    }

    [Fact]
    public void Feed_reader_has_no_text_search_and_no_offset()
    {
        var src = Src("RentNearBy.Infrastructure/Services/Outings/OutingFeedReader.cs");
        Assert.DoesNotContain("LIKE", src);
        Assert.DoesNotContain("OFFSET", src, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ST_DWithin", src);
    }

    [Fact]
    public void New_feed_files_have_no_text_search_and_no_offset()
    {
        foreach (var file in new[] { "RentNearBy.Infrastructure/Services/Outings/DestinationCounts.cs", "RentNearBy.Infrastructure/Services/Outings/OwnDistrictResolver.cs" })
        {
            var src = Src(file);
            Assert.DoesNotContain("LIKE", src);
            Assert.DoesNotContain("OFFSET", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("IConnectionMultiplexer", src);
        }
    }

    // Z3: the own district is the server-written OwnDistrictId; the phone-sent LastDistrictId never opens a district.
    [Fact]
    public void The_district_gate_never_reads_the_phone_sent_last_district()
    {
        Assert.DoesNotContain("LastDistrict", Src("RentNearBy.Infrastructure/Services/Outings/OwnDistrictResolver.cs"));
        Assert.DoesNotContain("LastDistrict", Src("RentNearBy.Infrastructure/Services/Outings/OutingFeedReader.cs"));
        Assert.DoesNotContain("LastDistrict", Src("RentNearBy.Api/Handlers/Trips/TripFeedHandlers.cs"));
        Assert.Contains("OfViewerAsync(head?.Profile?.OwnDistrictId", Src("RentNearBy.Infrastructure/Services/Outings/OutingFeedReader.cs"));
        var explore = Src("RentNearBy.Infrastructure/Services/Outings/ExploreReader.cs");
        Assert.DoesNotContain("LastDistrict", explore);
        Assert.Contains("var ownId = head.Profile?.OwnDistrictId;", explore);
        Assert.Contains("OfViewerAsync(ownId, ct)", explore);
        Assert.DoesNotContain("ownId =", explore.Replace("var ownId = head.Profile?.OwnDistrictId;", ""));
        Assert.Contains("OfViewerAsync(head.Profile?.OwnDistrictId", Src("RentNearBy.Api/Handlers/Trips/TripPeopleHandlers.cs"));
    }

    // The own district is written in one place only: the event-city statement, from the server-resolved point.
    [Fact]
    public void The_own_district_is_written_only_by_the_event_city_statement()
    {
        var root = Root();
        var writers = new[] { "RentNearBy.Api", "RentNearBy.Core", "RentNearBy.Infrastructure" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("\"OwnDistrictId\" =") || text.Contains("OwnDistrictId = ")))
            .Select(f => Path.GetFileName(f))
            .ToArray();
        Assert.Equal(["SocialProfileService.cs"], writers);
    }

    // The destination list is stored through the cache seam (pd:top), never a card cache of its own.
    [Fact]
    public void Destination_counts_use_the_shared_text_cache()
    {
        var src = Src("RentNearBy.Infrastructure/Services/Outings/DestinationCounts.cs");
        Assert.Contains("GetTextAsync(OutingFeedKeys.DestinationsTop", src);
        Assert.Contains("OutingFeedCache.DestinationsTtl", src);
    }

    [Fact]
    public void Feed_cache_touches_redis_only_through_the_guarded_store()
    {
        var src = Src("RentNearBy.Infrastructure/Services/Outings/OutingFeedCache.cs");
        Assert.DoesNotContain("IConnectionMultiplexer", src);
        Assert.Contains("RedisGuarded", src);
    }

    [Fact]
    public void Logs_carry_ids_only()
    {
        var logCall = new Regex(@"Log(Information|Warning|Error|Critical)\((?<args>[^;]*)\);", RegexOptions.Singleline);
        foreach (var file in LaneFiles.Where(f => f.Contains("/Services/")))
            foreach (Match m in logCall.Matches(Src(file)))
                foreach (var word in new[] { "Name", "Phone", "Title", "Text", "Note", "Latitude", "Reason", "About" })
                    Assert.False(Regex.IsMatch(m.Groups["args"].Value, @"\{" + word + @"\}"), $"{file}: a log names {word}");
    }

    [Fact]
    public void Hide_is_in_the_hide_service_and_the_admin_routes_use_it()
    {
        var handlers = Src("RentNearBy.Api/Handlers/Social/SocialAdminHandlers.cs");
        Assert.Contains("OutingHideService", handlers);
        Assert.DoesNotContain("Unpublish", handlers);
        var routes = Src("RentNearBy.Api/Endpoints/SocialAdminEndpoints.cs");
        Assert.Contains("\"/trips/{id:guid}/hide\"", routes);
        Assert.Contains("\"/trips/{id:guid}/unhide\"", routes);
        Assert.Contains("\"/outings/health\"", routes);
        Assert.DoesNotContain("unpublish", routes);
    }
}
