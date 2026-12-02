using System.Text.Json;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.TaxiRequests;

// LANES BE-6 final fix (S6 / S18): a new taxi request, a new stay enquiry and a travel details write refuse a locked,
// hidden, completed or deleted outing (OutingWriteGate); the owner reads ItemLockedByPlan with the limit data.
public class TaxiOutingGateTests
{
    private static Trip Plan(Action<Trip>? edit = null)
    {
        var trip = TripBuilder.Plan(Guid.NewGuid()).Build();
        edit?.Invoke(trip);
        return trip;
    }

    [Fact]
    public async Task A_live_outing_passes()
        => Assert.Null(await TaxiOutingGate.RefusalAsync(Plan(), Guid.NewGuid(), SocialTestSeams.Limits(4), default));

    [Fact]
    public async Task A_locked_outing_is_item_locked_by_plan_with_the_limit_data()
    {
        var refusal = await TaxiOutingGate.RefusalAsync(Plan(t => t.LockedAt = DateTime.UtcNow), Guid.NewGuid(), SocialTestSeams.Limits(4), default);
        Assert.Equal((409, SocialErrorTypes.ItemLockedByPlan), (refusal!.Status, refusal.Type));
        var data = JsonSerializer.SerializeToElement(refusal.Data);
        Assert.Equal("plan", data.GetProperty("kind").GetString());
        Assert.True(data.TryGetProperty("canUpgrade", out _));
        Assert.True(data.TryGetProperty("planState", out _));
        Assert.True(data.TryGetProperty("lockReason", out _));
    }

    [Fact]
    public async Task A_hidden_outing_is_outing_hidden()
        => Assert.Equal(SocialErrorTypes.OutingHidden,
            (await TaxiOutingGate.RefusalAsync(Plan(t => t.HiddenByAdminAt = DateTime.UtcNow), Guid.NewGuid(), null, default))!.Type);

    [Fact]
    public async Task A_completed_outing_is_trip_completed()
    {
        var refusal = await TaxiOutingGate.RefusalAsync(Plan(t => t.State = OutingStates.Completed), Guid.NewGuid(), null, default);
        Assert.Equal((409, SocialErrorTypes.TripCompleted), (refusal!.Status, refusal.Type));
    }

    [Fact]
    public async Task A_deleted_outing_is_not_found()
        => Assert.Equal(404, (await TaxiOutingGate.RefusalAsync(Plan(t => t.State = OutingStates.Deleted), Guid.NewGuid(), null, default))!.Status);
}
