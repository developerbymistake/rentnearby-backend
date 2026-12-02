using System.Text.Json;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be4;

namespace RentNearBy.Tests.Social;

// Post notify (owner 2026-11-27, Buddy_resume/post_notify/SPEC.md): the pure rules and the push copy. Use cases 3, 9, 11, 12,
// 13, 14, 25-29 (caps), 32 (one place for the numbers).
public class PostNotifyRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 27, 6, 0, 0, DateTimeKind.Utc); // 11:30 IST
    private static readonly DateOnly Today = new(2026, 11, 27);
    private static readonly Guid User = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Poster = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");

    private static string N(Guid id) => id.ToString("N");

    // ------------------------------------------------------------------ numbers in one place

    // ------------------------------------------------------------------ rolling 7-day caps (use cases 3, 25-27, 31)

    // ------------------------------------------------------------------ nearby toggle (use cases 1-3, 8)

    // ------------------------------------------------------------------ bump protection (use case 28)

    // ------------------------------------------------------------------ area (use cases 11, 18)

    [Fact]
    public void An_area_older_than_30_days_or_missing_is_stale()
    {
        Assert.False(PostNotifyRules.AreaFresh(null, Now));
        Assert.True(PostNotifyRules.AreaFresh(Now.AddDays(-30), Now));
        Assert.False(PostNotifyRules.AreaFresh(Now.AddDays(-30).AddMinutes(-1), Now));
    }

    [Fact]
    public void The_area_is_written_only_on_change_or_after_6_hours()
    {
        var d = Guid.NewGuid();
        Assert.True(PostNotifyRules.AreaNeedsWrite(null, null, d, Now));
        Assert.True(PostNotifyRules.AreaNeedsWrite(Guid.NewGuid(), Now, d, Now));
        Assert.False(PostNotifyRules.AreaNeedsWrite(d, Now.AddHours(-5), d, Now));
        Assert.True(PostNotifyRules.AreaNeedsWrite(d, Now.AddHours(-6), d, Now));
    }

    // ------------------------------------------------------------------ digest timing (use case 13)

    [Fact]
    public void The_digest_cutoff_is_07_00_ist_and_it_sends_only_until_21_00_ist()
    {
        Assert.Equal(new DateTime(2026, 11, 27, 1, 30, 0, DateTimeKind.Utc), PostNotifyRules.DigestCutoffUtc(Today));
        Assert.False(PostNotifyRules.DigestMaySend(new DateTime(2026, 11, 27, 1, 29, 0, DateTimeKind.Utc))); // 06:59 IST
        Assert.True(PostNotifyRules.DigestMaySend(new DateTime(2026, 11, 27, 1, 30, 0, DateTimeKind.Utc)));  // 07:00 IST
        Assert.True(PostNotifyRules.DigestMaySend(new DateTime(2026, 11, 27, 15, 29, 0, DateTimeKind.Utc))); // 20:59 IST
        Assert.False(PostNotifyRules.DigestMaySend(new DateTime(2026, 11, 27, 15, 30, 0, DateTimeKind.Utc))); // 21:00 IST
    }

    // ------------------------------------------------------------------ push copy (use cases 5, 12, 13, 15, 22)

    private static OutboxPushPayload Parse(string json) => JsonSerializer.Deserialize<OutboxPushPayload>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    // ------------------------------------------------------------------ typed errors (use cases 15, 16, 25)

}
