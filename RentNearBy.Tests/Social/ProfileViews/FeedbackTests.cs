using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Social.ProfileViews;

// POST /social/feedback (frame P11): text 10..2000 through PlainText, one per user per 7 days claimed on Users.LastFeedbackAt in
// the insert statement, appVersion from the header; admin list keyset (the live handler), clear all, admin push.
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
    public void The_weekly_claim_and_the_insert_are_one_statement()
    {
        Assert.StartsWith("WITH claim AS (", FeedbackService.InsertSql);
        Assert.Contains("UPDATE \"Users\" SET \"LastFeedbackAt\" = now()", FeedbackService.InsertSql);
        Assert.Contains("interval '7 days'", FeedbackService.InsertSql);
        Assert.Contains("FROM claim", FeedbackService.InsertSql);
        Assert.DoesNotContain(";", FeedbackService.InsertSql);
    }

    [Fact]
    public void The_next_send_is_seven_days_after_the_last_in_utc()
    {
        var last = new DateTime(2026, 12, 7, 9, 30, 0, DateTimeKind.Unspecified);
        var next = FeedbackService.NextAllowedAt(last);
        Assert.Equal(new DateTime(2026, 12, 14, 9, 30, 0), next);
        Assert.Equal(DateTimeKind.Utc, next.Kind);
        var data = JsonSerializer.SerializeToElement(FeedbackService.TooSoonData(last, next.AddHours(-1)));
        Assert.Equal("2026-12-14T09:30:00Z", data.GetProperty("nextAllowedAt").GetString());
        Assert.Equal(3600, data.GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public void Too_soon_is_a_429_of_its_own_type()
        => Assert.Equal(429, SocialErrorTypes.StatusOf(SocialErrorTypes.FeedbackTooSoon));

    // Nine letters outside the BMP are 18 UTF-16 units: the DB check counts 9 and would throw.
    [Fact]
    public void The_minimum_is_counted_in_code_points()
    {
        string Letters(int n) => string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x20000), n));
        Assert.False(OutingFields.Feedback(Letters(9)).Ok);
        Assert.True(OutingFields.Feedback(Letters(10)).Ok);
    }

    [Fact]
    public void The_push_body_is_one_short_line()
    {
        Assert.Equal("Asha: First line. Second line.", FeedbackAdminWorkerService.Body(" Asha ", "First line.\n\nSecond line."));
        Assert.StartsWith("A traveller: ", FeedbackAdminWorkerService.Body("", "Some feedback text."));
        var long_ = FeedbackAdminWorkerService.Body("A", new string('x', 500));
        Assert.Equal("A: " + new string('x', FeedbackAdminWorkerService.PreviewMax) + "...", long_);
    }

    [Fact]
    public void The_push_opens_the_admin_feedback_tab()
    {
        var id = Guid.NewGuid();
        var data = FeedbackAdminWorkerService.Destination(id).ToFcmData();
        Assert.Equal("/admin/feedback", data["action_route"]);
        Assert.Equal($"{{\"feedbackId\":\"{id}\"}}", data["action_args_json"]);
        Assert.Equal("feedback_received", NotificationTypes.ToWireValue(NotificationTypes.FeedbackReceived));
    }

    [Fact]
    public async Task The_push_message_goes_to_its_queue_and_a_broker_failure_is_swallowed()
    {
        var publisher = new RecordingPublisher();
        await FeedbackAdminPublisher.PublishAsync(publisher, new FeedbackAdminMessage { FeedbackId = Guid.NewGuid() });
        Assert.Equal("feedback.admin", Assert.Single(publisher.Published).Item1);

        var down = new RecordingPublisher(new InvalidOperationException("broker down"));
        Assert.Null(await Record.ExceptionAsync(() => FeedbackAdminPublisher.PublishAsync(down, new FeedbackAdminMessage())));
    }
}

public class FeedbackTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> UserAsync()
    {
        await using var ctx = CreateContext();
        return (await BuddySeed.UsersAsync(ctx, 1))[0];
    }

    private static FeedbackRequest Request(string text = "The plan page is very clear.")
        => new() { Text = text, ClientRequestId = Guid.NewGuid() };

    [IntegrationFact]
    public async Task Short_text_is_TextNotAllowed_and_long_text_is_TextTooLong()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        Assert.Equal(SocialErrorTypes.TextNotAllowed, (await svc.SendAsync(me, Request("too short"), null)).ErrorType);
        Assert.Equal(SocialErrorTypes.TextTooLong, (await svc.SendAsync(me, Request(new string('a', 2001)), null)).ErrorType);
        Assert.Equal(0, await ctx.Set<UserFeedback>().CountAsync(f => f.UserId == me));
        Assert.Null(await ctx.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.LastFeedbackAt).SingleAsync());
    }

    [IntegrationFact]
    public async Task One_a_week_then_FeedbackTooSoon_and_the_header_version_is_stored()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var publisher = new RecordingPublisher();
        var svc = new FeedbackService(ctx, new RedisGuarded(), publisher);
        Assert.True((await svc.SendAsync(me, Request(), "1.11.0")).Ok);
        var second = await svc.SendAsync(me, Request("One more thing to say here."), "1.11.0");
        Assert.Equal(SocialErrorTypes.FeedbackTooSoon, second.ErrorType);
        Assert.Equal(1, await ctx.Set<UserFeedback>().CountAsync(f => f.UserId == me && f.AppVersion == "1.11.0"));
        Assert.Single(publisher.Published);

        await ctx.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"LastFeedbackAt\" = now() - interval '7 days' WHERE \"Id\" = {me}");
        Assert.True((await svc.SendAsync(me, Request(), null)).Ok);
    }

    [IntegrationFact]
    public async Task Parallel_sends_save_one_row()
    {
        var me = await UserAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var own = CreateContext();
            return await new FeedbackService(own, new RedisGuarded()).SendAsync(me, Request(), null);
        }));
        Assert.Single(results, r => r.Ok);
        await using var ctx = CreateContext();
        Assert.Equal(1, await ctx.Set<UserFeedback>().CountAsync(f => f.UserId == me));
    }

    [IntegrationFact]
    public async Task Clear_all_deletes_every_row_twice_over_and_keeps_the_week()
    {
        var me = await UserAsync();
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        Assert.True((await svc.SendAsync(me, Request(), null)).Ok);
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };

        await SocialAdminHandlers.ClearFeedback(http, ctx, default);
        await SocialAdminHandlers.ClearFeedback(http, ctx, default);

        Assert.Equal(0, await ctx.Set<UserFeedback>().CountAsync());
        Assert.True(await ctx.Set<AdminAuditLog>().AnyAsync(a => a.Action == AdminAuditActions.FeedbackClear));
        Assert.Equal(SocialErrorTypes.FeedbackTooSoon, (await svc.SendAsync(me, Request(), null)).ErrorType);
    }

    [IntegrationFact]
    public async Task Admin_list_pages_newest_first()
    {
        await using var ctx = CreateContext();
        var svc = new FeedbackService(ctx, new RedisGuarded());
        for (var i = 0; i < 3; i++)
            await svc.SendAsync(await UserAsync(), Request($"Feedback number {i} here."), null);
        var first = await SocialAdminHandlers.FeedbackPageAsync(
            ctx, SocialAdminHandlers.NewestAt, SocialAdminHandlers.NewestId, 1, 2, default);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        Assert.True(first.Items[0].CreatedAt >= first.Items[1].CreatedAt);
    }
}
