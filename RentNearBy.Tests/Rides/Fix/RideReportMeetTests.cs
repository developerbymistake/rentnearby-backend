using System.Text.Json;
using RentNearBy.Core.DTOs.Social;

namespace RentNearBy.Tests.Rides.Fix;

// Gap: the admin report block of a ride left out the meeting point text (name, detail, typed landmark).
public class RideReportMeetTests
{
    [Fact]
    public void The_trip_post_block_carries_the_meeting_point_text()
    {
        var json = JsonSerializer.Serialize(new ReportTripPostDto { MeetName = "N", MeetDetail = "D", MeetLandmark = "L" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"meetName\":\"N\"", json);
        Assert.Contains("\"meetDetail\":\"D\"", json);
        Assert.Contains("\"meetLandmark\":\"L\"", json);
    }

    [Fact]
    public void Enrich_reads_the_meet_columns_and_fills_them_for_a_ride_only()
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(),
            "RentNearBy.Infrastructure", "Services", "Social", "SocialReportService.cs"));
        Assert.Contains("t.Kind, t.MeetName, t.MeetDetail, t.MeetLandmark", src);
        Assert.Contains("MeetName = o.Kind == OutingKinds.Ride ? o.MeetName : null", src);
        Assert.Contains("MeetDetail = o.Kind == OutingKinds.Ride ? o.MeetDetail : null", src);
        Assert.Contains("MeetLandmark = o.Kind == OutingKinds.Ride ? o.MeetLandmark : null", src);
    }
}
