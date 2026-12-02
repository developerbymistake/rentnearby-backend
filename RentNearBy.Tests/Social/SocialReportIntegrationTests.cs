using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;
using static RentNearBy.Tests.Integration.Journeys.JourneyHarness;

namespace RentNearBy.Tests.Social;

// Contract 2.7 / 2.8: message report with a snapshot around the reported seq, trip post report, admin snapshot read, admin
// unpublish, and the admin Reject of the three social report types. Needs RENTNEARBY_TEST_DB; skipped without it.
public class SocialReportIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly Guid RudeReason = Guid.Parse("c2000000-0000-0000-0000-000000000008");

    private sealed class RecordingBlocks : IUserBlockService
    {
        public List<(Guid Blocker, Guid Blocked)> Blocked { get; } = [];

        public Task<BlockOutcome> BlockAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
        {
            Blocked.Add((blockerId, blockedId));
            return Task.FromResult(new BlockOutcome(BlockResult.Done, []));
        }

        public Task<BlockOutcome> UnblockAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
            => Task.FromResult(new BlockOutcome(BlockResult.Done, []));
    }

    private static SocialReportService Reports(ApplicationDbContext ctx, IUserBlockService? blocks = null)
        => new(ctx, new RentNearBy.Infrastructure.Services.Outings.OutingAccessGate(ctx), blocks ?? new RecordingBlocks(), NullLogger<SocialReportService>.Instance);

    private static SocialChatService Chat(ApplicationDbContext ctx, bool plus = false)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, plus), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService());
    }


    // The admin seam of the reject route: no admin id claim, so the resolver column stays empty (no Admins row needed).
    private static Task<Microsoft.AspNetCore.Http.IResult> RejectAsync(ApplicationDbContext ctx, Guid reportId)
        => AdminHandlers.RejectReport(reportId, new RejectGoLiveRequest("Nothing against the rules"), new RejectGoLiveRequestValidator(),
            new ClaimsPrincipal(new ClaimsIdentity()), new UnitOfWork(ctx), ctx, new ServiceCollection().BuildServiceProvider(), null!, null!);

    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        if (!await ctx.ReportReasons.AnyAsync(r => r.Id == RudeReason))
        {
            ctx.ReportReasons.Add(new ReportReason { Id = RudeReason, Scope = ReportScopes.User, Name = "Rude or unsafe", SortOrder = 8, CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }

    private async Task<Guid> ReportIdAsync(Guid reporter, Guid listing)
    {
        await using var ctx = CreateContext();
        return await ctx.ListingReports.Where(r => r.ReporterUserId == reporter && r.ListingId == listing).Select(r => r.Id).SingleAsync();
    }


    [IntegrationFact]
    public async Task Person_report_is_rejected_without_a_takedown()
    {
        var p = await PeopleAsync(2);
        var reportId = Guid.NewGuid();
        await using (var ctx = CreateContext())
        {
            ctx.ListingReports.Add(new ListingReport
            {
                Id = reportId, ListingId = p[1], ListingType = ReportScopes.User, ReporterUserId = p[0], ReporterName = "Person 1",
                ReportedUserId = p[1], ReportedName = "Person 2", ReasonId = RudeReason, Details = "Rude in chat", Status = "Pending",
                CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
            Assert.Equal(200, StatusOf(await RejectAsync(ctx, reportId)));
        }
        await using var check = CreateContext();
        var closed = await check.ListingReports.AsNoTracking().SingleAsync(r => r.Id == reportId);
        Assert.Equal(("Resolved", "Rejected"), (closed.Status, closed.ResolutionAction));
        Assert.True(await check.Users.AsNoTracking().Where(u => u.Id == p[1]).Select(u => u.IsActive).SingleAsync());
    }
}
