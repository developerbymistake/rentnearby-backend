using System.Text.RegularExpressions;

namespace RentNearBy.Tests.Trips;

// LANES BE-6 final fix (U40): after create, PUT /trips/{id}/travel is the ONLY writer of plan dates. No other Api or
// Infrastructure file sets StartDate, EndDate or DateMode on a Trips row (raw SQL or EF ExecuteUpdate); the create path
// writes them on the new row only.
public class TravelIsOnlyDateWriterTests
{
    private static readonly string[] AllowedFiles =
    [
        Path.Combine("RentNearBy.Api", "Handlers", "TripTravelHandlers.cs"),
        // An event edit mirrors the IST day of the new EventAt into StartDate / EndDate (an event has no plan dates).
        Path.Combine("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"),
    ];

    private static readonly Regex SqlSet = new(@"UPDATE\s+""Trips""[^;]*?SET[^;]*?""(StartDate|EndDate|DateMode)""\s*=", RegexOptions.Singleline);
    private static readonly Regex EfSet = new(@"SetProperty\(\s*t\s*=>\s*t\.(StartDate|EndDate|DateMode)\b");

    public static IEnumerable<object[]> SourceFiles()
    {
        var root = Root();
        return new[] { "RentNearBy.Api", "RentNearBy.Infrastructure" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
            .Select(f => new object[] { Path.GetRelativePath(root, f) });
    }

    [Theory]
    [MemberData(nameof(SourceFiles))]
    public void No_other_file_writes_plan_dates(string file)
    {
        if (AllowedFiles.Contains(file)) return;
        var text = File.ReadAllText(Path.Combine(Root(), file));
        Assert.False(SqlSet.IsMatch(text), $"{file} writes plan dates in SQL; only PUT /trips/{{id}}/travel may");
        Assert.False(EfSet.IsMatch(text) && text.Contains("db.Trips", StringComparison.Ordinal),
            $"{file} writes plan dates through EF; only PUT /trips/{{id}}/travel may");
    }

    [Fact]
    public void The_travel_handler_writes_the_dates_under_the_version()
    {
        var text = File.ReadAllText(Path.Combine(Root(), AllowedFiles[0]));
        Assert.Contains("t.EditVersion == body.Version", text);
        Assert.Matches(EfSet, text);
        Assert.Contains("TripGuards.LockTripRowAsync(db, tripId)", text);
        Assert.Contains("TripPlanLock.UpdateRefusal(", text);
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
