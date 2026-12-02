using System.Text.RegularExpressions;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// P25 and 07 D1 / D4: taxis of a plan or an event go only through the taxi request. The day-keyed local taxi writers of the
// planner (lead create, "I booked", lead update, journey car booking) are gone; the guard rule itself stays for any caller.
public class LegacyTaxiGuardTests
{
    [Fact]
    public void Legacy_local_taxi_create_is_blocked_only_while_a_request_is_active()
    {
        Assert.Null(TripPlanLock.LegacyTaxiBlock(false));
        Assert.NotNull(TripPlanLock.LegacyTaxiBlock(true));
    }

    [Fact]
    public void Guard_answer_is_409_taxi_request_active_with_the_contract_message()
    {
        var refusal = TripPlanLock.LegacyTaxiBlock(true)!;
        Assert.Equal(409, refusal.StatusCode);
        Assert.Equal("TaxiRequestActive", refusal.ErrorType);
        Assert.Equal("This trip already has a taxi request. Update the app to see it.", refusal.Message);
        Assert.Null(refusal.Data);
    }

    [Theory]
    [InlineData("CreateLeadsAsync")]
    [InlineData("CreateTaxiBooking")]
    [InlineData("CreateSegmentBookingAsync")]
    [InlineData("UpdateLead")]
    [InlineData("BuildLeadContext")]
    public void Day_keyed_local_taxi_writers_are_gone(string method)
        => Assert.DoesNotMatch(new Regex(@"static [^\n]*\b" + method + @"\("), Source());


    private static string Source()
        => File.ReadAllText(Path.Combine(RepoRoot(), "RentNearBy.Api", "Handlers", "TripEnquiryHandlers.cs"));

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
