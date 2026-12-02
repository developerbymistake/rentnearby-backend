using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Social.ProfileViews;

// POST /social/feedback (frame P11): text 10..2000 through PlainText, at most 5 per rolling 24 h counted in SQL, appVersion from
// the header (cleaned, 20 characters at most); admin list keyset.
public class FeedbackRulesTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("1.11.0", "1.11.0")]
    [InlineData("1.11.0+86 (beta)", "1.11.0+86beta")]
    [InlineData("<script>", "script")]
    public void App_version_header_is_cleaned(string? header, string? expected) => Assert.Equal(expected, FeedbackService.CleanVersion(header));

    [Fact]
    public void App_version_is_capped() => Assert.Equal(OutingLimits.AppVersionMax, FeedbackService.CleanVersion(new string('9', 50))!.Length);

    [Fact]
    public void The_five_a_day_cap_lives_in_the_insert() => Assert.Contains($"< {OutingLimits.FeedbackPerDay}", FeedbackService.InsertSql);
}

public class FeedbackTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> UserAsync()
    {
        await using var ctx = CreateContext();
        return (await BuddySeed.UsersAsync(ctx, 1))[0];
    }

    [IntegrationFact]
    public async Task Short_text_is_TextNotAllowed_and_long_text_is_TextTooLong()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        Assert.Equal(SocialErrorTypes.TextNotAllowed, (await svc.SendAsync(me, new FeedbackRequest { Text = "too short", ClientRequestId = Guid.NewGuid() }, null)).ErrorType);
        Assert.Equal(SocialErrorTypes.TextTooLong, (await svc.SendAsync(me, new FeedbackRequest { Text = new string('a', 2001), ClientRequestId = Guid.NewGuid() }, null)).ErrorType);
        Assert.Equal(0, await ctx.Set<UserFeedback>().CountAsync(f => f.UserId == me));
    }

    [IntegrationFact]
    public async Task Five_a_day_then_TooManyRequests_and_the_header_version_is_stored()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        for (var i = 0; i < OutingLimits.FeedbackPerDay; i++)
            Assert.True((await svc.SendAsync(me, new FeedbackRequest { Text = $"The plan page is clear {i}.", ClientRequestId = Guid.NewGuid() }, "1.11.0")).Ok);
        var sixth = await svc.SendAsync(me, new FeedbackRequest { Text = "One more thing to say here.", ClientRequestId = Guid.NewGuid() }, "1.11.0");
        Assert.Equal(SocialErrorTypes.TooManyRequests, sixth.ErrorType);
        Assert.Equal(OutingLimits.FeedbackPerDay, await ctx.Set<UserFeedback>().CountAsync(f => f.UserId == me && f.AppVersion == "1.11.0"));
    }

    [IntegrationFact]
    public async Task Admin_list_pages_newest_first()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        for (var i = 0; i < 3; i++)
            await svc.SendAsync(me, new FeedbackRequest { Text = $"Feedback number {i} here.", ClientRequestId = Guid.NewGuid() }, null);
        var first = await svc.AdminPageAsync(null, 2);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        Assert.True(first.Items[0].CreatedAt >= first.Items[1].CreatedAt);
    }
}
