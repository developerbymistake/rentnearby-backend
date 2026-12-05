using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Social.Nudges;

// Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it. The last seat closes the other waiting requests in the same
// transaction, tells those people once and frees their open-request limit.
public class SeatsFullIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Accepting_into_the_last_seat_closes_the_others_and_tells_them()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var first = await OutingJoinKit.SeekerAsync(ctx);
        var second = await OutingJoinKit.SeekerAsync(ctx);
        var third = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, seats: 2);
        var kit = new OutingJoinKit(ctx);
        var ids = new List<Guid>();
        foreach (var who in new[] { first, second, third })
            ids.Add((await kit.Joins.SendAsync(who, trip, new JoinRequestBody { ClientRequestId = Guid.NewGuid() })).Value!.RequestId!.Value);

        Assert.True((await kit.Joins.AcceptAsync(owner, ids[0])).Ok);
        Assert.Equal(JoinRequestStatuses.Waiting, await StatusAsync(ids[1]));

        Assert.True((await kit.Joins.AcceptAsync(owner, ids[1])).Ok);

        Assert.Equal(JoinRequestStatuses.Closed, await StatusAsync(ids[2]));
        await using var check = CreateContext();
        var notice = await check.Set<UserNotice>().SingleAsync(n => n.UserId == third && n.Kind == NoticeKinds.JoinSeatsFull);
        Assert.Equal((trip, owner), (notice.TripId, notice.ActorUserId!.Value));
        Assert.False(await check.Set<UserNotice>().AnyAsync(n => n.UserId == owner && n.Kind == NoticeKinds.JoinRequest));
        Assert.Equal(1, await check.OutboxMessages.CountAsync(o => o.Key == $"seatsfull:{ids[2]:N}"));
        Assert.False(await check.OutboxMessages.AnyAsync(o => o.Key == $"seatsfull:{ids[0]:N}" || o.Key == $"seatsfull:{ids[1]:N}"));
        Assert.False(await check.Set<TripJoinRequest>().AnyAsync(r => r.RequesterId == third && r.Status == JoinRequestStatuses.Waiting));
        var row = Assert.Single((await kit.NoticeReader.TabPageAsync(third, "plans", null, 20)).Items);
        Assert.Equal((NoticeKinds.JoinSeatsFull, trip), (row.Kind, row.TripId!.Value));
        Assert.False(string.IsNullOrEmpty(row.TripTitle));
    }

    [IntegrationFact]
    public async Task The_invite_link_taking_the_last_seat_closes_a_waiting_request_and_a_free_seat_closes_none()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var asker = await OutingJoinKit.SeekerAsync(ctx);
        var linked = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: 1);
        var kit = new OutingJoinKit(ctx);
        var request = await OutingSeed.JoinRequestAsync(ctx, trip, owner, asker);

        await using (var free = CreateContext())
        await using (var tx = await free.Database.BeginTransactionAsync())
        {
            Assert.Empty(await OutingSeatsFull.CloseWaitingAsync(free, new NoticeWriter(free), trip, Guid.Empty));
            await tx.CommitAsync();
        }
        Assert.Equal(JoinRequestStatuses.Waiting, await StatusAsync(request));

        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        Assert.True((await kit.Links.RedeemAsync(linked, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() })).Ok);

        Assert.Equal(JoinRequestStatuses.Closed, await StatusAsync(request));

        // A seats edit has no joiner: a request still waiting on the full outing closes too.
        var late = await OutingSeed.JoinRequestAsync(ctx, trip, owner, await OutingJoinKit.SeekerAsync(ctx));
        await using (var edit = CreateContext())
        await using (var tx = await edit.Database.BeginTransactionAsync())
        {
            Assert.Single(await OutingSeatsFull.CloseWaitingAsync(edit, new NoticeWriter(edit), trip, Guid.Empty));
            await tx.CommitAsync();
        }
        Assert.Equal(JoinRequestStatuses.Closed, await StatusAsync(late));
    }

    private async Task<string> StatusAsync(Guid request)
    {
        await using var c = CreateContext();
        return (await c.Set<TripJoinRequest>().AsNoTracking().SingleAsync(r => r.Id == request)).Status;
    }
}
