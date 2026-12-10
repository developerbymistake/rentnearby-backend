using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Tests.FaceStages;

// The delivery rule of the admin push, without a database or FCM.
public class FaceReviewAdminPushTests
{
    private static readonly DateTime Newest = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private static async Task<(int Sent, List<string> Invalid)> Send(Func<string, Task<bool>> send, params string[] tokens)
    {
        var invalid = new List<string>();
        var sent = await FaceReviewAdminPush.SendToAllAsync(tokens, send, t => { invalid.Add(t); return Task.CompletedTask; }, NullLogger.Instance);
        return (sent, invalid);
    }

    private static void StaysNews(int sent)
    {
        var announced = FaceReviewAdminPush.Announced(DateTime.MinValue, Newest, sent);
        Assert.True(FaceReviewAdminPush.IsNews(Newest, announced));
    }

    [Fact]
    public async Task With_no_admin_device_token_the_check_is_not_marked_announced()
    {
        var (sent, _) = await Send(_ => throw new InvalidOperationException("must not send"));
        Assert.Equal(0, sent);
        StaysNews(sent);
    }

    [Fact]
    public async Task With_every_send_failing_the_check_is_not_marked_announced()
    {
        var (sent, invalid) = await Send(t => t == "dead" ? Task.FromResult(false) : throw new InvalidOperationException("fcm"), "dead", "down");
        Assert.Equal(0, sent);
        Assert.Equal(["dead"], invalid);
        StaysNews(sent);
    }

    [Fact]
    public async Task One_successful_send_marks_it_announced()
    {
        var (sent, invalid) = await Send(t => Task.FromResult(t == "good"), "dead", "good");
        Assert.Equal(1, sent);
        Assert.Equal(["dead"], invalid);
        Assert.False(FaceReviewAdminPush.IsNews(Newest, FaceReviewAdminPush.Announced(DateTime.MinValue, Newest, sent)));
    }
}
