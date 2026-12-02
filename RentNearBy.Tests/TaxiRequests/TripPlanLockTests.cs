using System.Text.Json;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

// 07 D7 / C-3: while a taxi request or booking, or a booked stay, is active the city, dates, date mode, people and the
// event time and place are frozen; places, manual days, title and seats stay free.
public class TripPlanLockTests
{
    private static readonly Guid RequestId = Guid.Parse("3f9a6c2d-1b7e-4f0a-8c55-2e7d9b4a6101");

    private static readonly PlanLockFacts Stored = new(210000001, new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21), "X", 2, 1, null, null);

    private static readonly PlanLockFacts Event = new(210000001, new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7), null, null, null,
        new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc), "Tallital Boat Club");

    [Fact]
    public void Same_facts_are_not_structural() => Assert.False(TripPlanLock.IsStructuralChange(Stored, Stored with { }));

    public static IEnumerable<object[]> Changes() =>
    [
        [Stored with { CityKey = 210000002 }],
        [Stored with { Start = new DateOnly(2026, 12, 19) }],
        [Stored with { End = new DateOnly(2026, 12, 20) }],
        [Stored with { DateMode = "R", Start = null, End = null }],
        [Stored with { Adults = 3 }],
        [Stored with { Children = 0 }],
        [Stored with { Adults = null, Children = null }],
    ];

    [Theory]
    [MemberData(nameof(Changes))]
    public void City_dates_mode_and_people_are_structural(PlanLockFacts incoming)
        => Assert.True(TripPlanLock.IsStructuralChange(Stored, incoming));

    [Fact]
    public void Event_time_and_place_are_structural()
    {
        Assert.True(TripPlanLock.IsStructuralChange(Event, Event with { EventAt = Event.EventAt!.Value.AddHours(1) }));
        Assert.True(TripPlanLock.IsStructuralChange(Event, Event with { EventPlace = "Mall Road" }));
        Assert.False(TripPlanLock.IsStructuralChange(Event, Event with { EventAt = DateTime.SpecifyKind(Event.EventAt!.Value, DateTimeKind.Utc) }));
    }

    [Fact]
    public void Message_matches_the_contract_for_both_reasons()
    {
        Assert.Equal("Plan is locked while your taxi request is active. Cancel the request to edit.",
            TripPlanLock.MessageFor(PlanLockReasons.TaxiRequestActive));
        Assert.Equal("Plan is locked while your booking is active. Cancel the booking to edit.",
            TripPlanLock.MessageFor(PlanLockReasons.TaxiBookingActive));
        Assert.Equal("Cancel the taxi request first.", TripPlanLock.DeleteMessage);
    }

    [Fact]
    public void Locked_structural_refusal_equals_the_contract_sample()
    {
        var refusal = TripPlanLock.UpdateRefusal(PlanLockReasons.TaxiRequestActive, RequestId, Stored, Stored with { Adults = 4 });

        Assert.NotNull(refusal);
        using var sample = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TaxiRequests", "Samples", "error_plan_locked.json")));
        var root = sample.RootElement;
        Assert.Equal(root.GetProperty("code").GetInt32(), refusal.StatusCode);
        Assert.Equal(root.GetProperty("error").GetProperty("type").GetString(), refusal.ErrorType);
        Assert.Equal(root.GetProperty("error").GetProperty("message").GetString(), refusal.Message);
        Assert.Equal(root.GetProperty("data").GetProperty("reason").GetString(), refusal.Data!.Reason);
        Assert.Equal(root.GetProperty("data").GetProperty("requestId").GetGuid(), refusal.Data.RequestId);
    }

    [Fact]
    public void Unlocked_or_non_structural_write_is_not_refused()
    {
        Assert.Null(TripPlanLock.UpdateRefusal(null, null, Stored, Stored with { Adults = 4 }));
        Assert.Null(TripPlanLock.UpdateRefusal(PlanLockReasons.TaxiBookingActive, RequestId, Stored, Stored with { }));
        Assert.Equal(TripPlanLock.MessageFor(PlanLockReasons.StayBookingActive),
            TripPlanLock.UpdateRefusal(PlanLockReasons.StayBookingActive, null, Stored, Stored with { End = new DateOnly(2026, 12, 22) },
                Guid.NewGuid())!.Message);
    }

    [Fact]
    public void Delete_is_refused_only_while_locked()
    {
        Assert.Null(TripPlanLock.DeleteRefusal(null, null));
        var refusal = TripPlanLock.DeleteRefusal(PlanLockReasons.TaxiBookingActive, RequestId);
        Assert.NotNull(refusal);
        Assert.Equal(409, refusal.StatusCode);
        Assert.Equal(TaxiRequestErrorTypes.PlanLocked, refusal.ErrorType);
        Assert.Equal("Cancel the taxi request first.", refusal.Message);
        Assert.Equal(PlanLockReasons.TaxiBookingActive, refusal.Data!.Reason);
        Assert.Equal(RequestId, refusal.Data.RequestId);
    }

    [Fact]
    public void Lock_reader_sql_repeats_the_active_index_filter()
    {
        Assert.Contains("\"TripId\" = @tripId", TripPlanLockReader.ActiveRequestSql);
        Assert.Contains($"\"Status\" IN ({RequestStates.ActiveSqlList})", TripPlanLockReader.ActiveRequestSql);
        Assert.Contains("FROM \"TaxiRequests\"", TripPlanLockReader.ActiveRequestSql);
    }

    [Fact]
    public void Plan_locked_data_type_is_the_contract_dto() => Assert.IsType<PlanLockedData>(
        TripPlanLock.DeleteRefusal(PlanLockReasons.TaxiRequestActive, RequestId)!.Data);
}
