using System.Reflection;
using System.Text.RegularExpressions;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// FB-W1 / FB-W2 / FB-W3: one writer of the lifetime counters, never exposed outside the admin user DTO.
public class CompletionCounterGuardTests
{
    internal static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Solution root not found");
    }

    private static IEnumerable<string> ProductionSources()
    {
        var sep = Path.DirectorySeparatorChar;
        return new[] { "RentNearBy.Api", "RentNearBy.Infrastructure", "RentNearBy.Core" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(Root(), p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}Migrations{sep}"));
    }

    // A write is a C# assignment, an EF SetProperty, or an SQL SET of the column.
    private static readonly Regex Write = new(
        "(CompletedTripsCount|CompletedBookingsCount)\\s*\\+?=(?!=)|SetProperty\\([^)]*Completed(Trips|Bookings)Count|\"Completed(Trips|Bookings)Count\\\\?\"\\s*=",
        RegexOptions.Compiled);

    [Fact]
    public void Counters_are_written_only_by_the_counter_class()
    {
        var offenders = ProductionSources()
            .Where(f => !f.EndsWith("TripCompletionCounter.cs", StringComparison.Ordinal))
            .Where(f => Write.IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("user.CompletedTripsCount = 0;")]
    [InlineData("u.CompletedBookingsCount += 1;")]
    [InlineData(".SetProperty(u => u.CompletedTripsCount, 0)")]
    [InlineData("UPDATE \"Users\" SET \"CompletedBookingsCount\" = 0")]
    public void Guard_pattern_sees_every_kind_of_write(string code) => Assert.Matches(Write, code);

    [Fact]
    public void Counter_class_holds_every_write()
    {
        Assert.Contains("\"CompletedTripsCount\" = u.\"CompletedTripsCount\" + 1", TripCompletionCounter.TripSql);
        Assert.Contains("\"CompletedBookingsCount\" = u.\"CompletedBookingsCount\" + g.n", TripCompletionCounter.HostsSql);
        Assert.Contains("\"CompletedBookingsCount\" = u.\"CompletedBookingsCount\" + 1", TripCompletionCounter.TaxiBookingSql);
    }

    [Fact]
    public void Guards_claim_each_row_once_and_values_are_bound()
    {
        foreach (var sql in new[] { TripCompletionCounter.TripSql, TripCompletionCounter.HostsSql, TripCompletionCounter.TaxiBookingSql })
        {
            Assert.Contains("\"CompletionCountedAt\" IS NULL", sql);
            Assert.DoesNotContain("{", sql);
        }
        Assert.Contains("t.\"EndDate\" IS NOT NULL AND t.\"EndDate\" < @today", TripCompletionCounter.TripSql);
        Assert.Contains("e.\"CheckOut\" < @today", TripCompletionCounter.HostsSql);
        Assert.Contains("b.\"StartedAt\" IS NOT NULL", TripCompletionCounter.TaxiBookingSql);
    }

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts])).Replace("\r\n", "\n");

    // The body of one method: from its signature to the next member at the same indent.
    private static string Body(string src, string signature)
    {
        var at = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{signature} not found");
        var next = src.IndexOf("\n    }\n", at, StringComparison.Ordinal);
        Assert.True(next > at, $"{signature} has no end");
        return src[at..next];
    }

    private static void StatusThenCounterThenCommit(string body, string statusWrite, string counter)
    {
        var tx = body.IndexOf("BeginTransactionAsync", StringComparison.Ordinal);
        var status = body.IndexOf(statusWrite, StringComparison.Ordinal);
        var count = body.IndexOf(counter, StringComparison.Ordinal);
        var commit = body.IndexOf("tx.CommitAsync", StringComparison.Ordinal);
        Assert.True(tx >= 0, "no transaction");
        Assert.True(status > tx, "status write is not inside the transaction");
        Assert.True(count > status, "counter does not follow the status write");
        Assert.True(commit > count, "commit does not follow the counter");
    }

    [Fact]
    public void Counter_runs_at_each_completion_site()
    {
        Assert.Contains("TripCompletionCounter.CountCompletedTripInTxAsync",
            Source("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"));
        Assert.Contains("TripCompletionCounter.CountCompletedTripsInTxAsync",
            Source("RentNearBy.Infrastructure", "Services", "TripTimerService.cs"));
        Assert.Contains("TripCompletionCounter.CountTaxiBookingInTxAsync",
            Source("RentNearBy.Infrastructure", "Services", "TaxiRequests", "TaxiBookingService.cs"));
    }

    [Fact]
    public void Manual_complete_counts_inside_the_transaction_after_the_status_write()
    {
        var body = Body(Source("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"),
            "private async Task<OutingResult<OutingPageDto>?> CompleteInTxAsync(");
        StatusThenCounterThenCommit(body, "ExecuteSqlRawAsync(CompleteSql", "TripCompletionCounter.CountCompletedTripInTxAsync");
    }

    [Fact]
    public void Completion_sweep_counts_inside_the_transaction_after_the_status_write()
    {
        var body = Body(Source("RentNearBy.Infrastructure", "Services", "TripTimerService.cs"),
            "public static async Task<IReadOnlyList<Guid>> RunBatchAsync(");
        StatusThenCounterThenCommit(body, "SqlQueryRaw<Guid>(BatchSql", "TripCompletionCounter.CountCompletedTripsInTxAsync");
        Assert.Contains($"SET \"State\" = '{RentNearBy.Core.Models.Outings.OutingStates.Completed}'", OutingCompletionSweep.BatchSql);
    }

    private static List<string> DtosExposing(params string[] names) => typeof(AdminUserDto).Assembly.GetTypes()
        .Where(t => t.Namespace != null && t.Namespace.StartsWith("RentNearBy.Core.DTOs", StringComparison.Ordinal))
        .Where(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => names.Contains(p.Name)))
        .Select(t => t.Name)
        .Order(StringComparer.Ordinal)
        .ToList();

    [Fact]
    public void Only_the_admin_user_dto_exposes_the_bookings_counter_and_the_raw_columns()
        => Assert.Equal([nameof(AdminUserDto)], DtosExposing("CompletedBookings", "CompletedTripsCount", "CompletedBookingsCount"));

}
