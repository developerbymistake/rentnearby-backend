using System.Text.Json;

namespace RentNearBy.Tests.Trips;

// 07 D13 / R6: the shared sample ContractSamples/stay_enquiry_text.json pins the host text; the app copy of the same file
// pins its preview, so the two can never drift.
public class StayEnquiryTextContractTests
{
    private sealed record Case(string City, int Adults, int Children, DateOnly CheckIn, DateOnly CheckOut, List<string> Places, string Text);

    private sealed record Sample(string Rule, List<Case> Cases);

    public static IEnumerable<object[]> Cases()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        var path = Path.Combine(dir!.FullName, "RentNearBy.Tests", "ContractSamples", "stay_enquiry_text.json");
        var sample = JsonSerializer.Deserialize<Sample>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return sample.Cases.Select((c, i) => new object[] { i, c.City, c.Adults, c.Children, c.CheckIn, c.CheckOut, c.Places.ToArray(), c.Text });
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Server_text_equals_the_shared_sample(int index, string city, int adults, int children, DateOnly checkIn, DateOnly checkOut,
        string[] places, string text)
    {
        Assert.True(index >= 0);
        var ctx = new TripEnquiryContext { City = city, Adults = adults, Kids = children, Places = places.Length == 0 ? null : [.. places] };
        Assert.Equal(text, TripEnquiryText.BuildStay(ctx, checkIn, checkOut));
    }
}
