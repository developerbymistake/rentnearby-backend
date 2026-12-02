using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.AdminOps;

// After an admin hide: the owner and members still read the page and every write answers 409 OutingHidden; a stranger and a
// former visitor get 404 (one shape); the feed drops it; a private outing is hidden the same way. Needs RENTNEARBY_TEST_DB.
public class HiddenOutingTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationTheory]
    [InlineData(OutingVisibilities.Public)]
    [InlineData(OutingVisibilities.InviteOnly)]
    public async Task Owner_and_member_keep_the_page_a_stranger_gets_not_found(string visibility)
    {
        Guid owner, member, stranger, trip;
        await using (var ctx = CreateContext())
        {
            var u = await BuddySeed.UsersAsync(ctx, 3);
            (owner, member, stranger) = (u[0], u[1], u[2]);
            await SocialSeed.ProfileAsync(ctx, stranger);
            trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity(), visibility);
            await BuddySeed.MembersAsync(ctx, trip, owner, [member]);
            await AdminKit.Hides(ctx).HideAsync(trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, trip, "Fake plan"));
        }

        await using var read = CreateContext();
        var access = new OutingAccessGate(read);
        Assert.Equal(OutingRole.Owner, await access.RoleAsync(owner, trip));
        Assert.Equal(OutingRole.Joined, await access.RoleAsync(member, trip));
        Assert.Equal(OutingRole.None, await access.RoleAsync(stranger, trip));
        var facts = await access.ReadAsync(owner, trip);
        Assert.True(facts.Hidden);
        Assert.Equal(SocialErrorTypes.OutingHidden, OutingWriteGate.Refusal(facts.State, null, DateTime.UtcNow, isOwner: true));
    }

    [IntegrationFact]
    public async Task A_hidden_public_outing_leaves_the_feed_at_once()
    {
        var city = FeedKit.NewCity();
        Guid viewer, trip;
        await using (var ctx = CreateContext())
        {
            var u = await BuddySeed.UsersAsync(ctx, 2);
            viewer = u[1];
            await SocialSeed.ProfileAsync(ctx, viewer);
            trip = await FeedKit.PlanAsync(ctx, u[0], city);
            await AdminKit.Hides(ctx).HideAsync(trip, AdminKit.Audit(ctx, AdminAuditActions.OutingHide, trip, "Fake plan"));
        }
        await using var read = CreateContext();
        Assert.Empty((await FeedKit.Reader(Db, read).FeedAsync(viewer, FeedKit.Plans(city))).Page!.Items);
    }
}

public class HiddenWriteGateTests
{
    [Fact]
    public void Write_gate_answers_hidden_before_locked_and_never_a_billing_word_to_others()
    {
        var now = DateTime.UtcNow;
        Assert.Equal(SocialErrorTypes.OutingHidden, OutingWriteGate.Refusal(OutingStates.Active, now, now, isOwner: true));
        Assert.Equal(SocialErrorTypes.OutingHidden, OutingWriteGate.Refusal(OutingStates.Active, null, now, isOwner: false));
    }
}
