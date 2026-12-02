using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.Outings.Edge;

namespace RentNearBy.Tests.Outings.Security;

// R-M11 / 5.15: the watch group outing_{id} is joined only after the same membership answer the REST read uses
// (IOutingAccess: owner or joined); a member who leaves, is removed or is blocked stops watching.
public class WatchOutingTests
{
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static RecordingLimiter Open => new();

    [Theory]
    [InlineData(OutingRole.Owner, true)]
    [InlineData(OutingRole.Joined, true)]
    [InlineData(OutingRole.Invitee, false)]
    [InlineData(OutingRole.Visitor, false)]
    [InlineData(OutingRole.None, false)]
    public async Task Only_the_owner_or_a_joined_member_may_watch(OutingRole role, bool joins)
    {
        var groups = new HubGroupLog();
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Guid.NewGuid())), groups);

        var answer = await hub.WatchOuting(Trip.ToString(), new FakeAccess((_, _) => role), Open);

        IReadOnlyList<string> expected = joins ? [OutingLive.WatchGroup(Trip)] : [];
        Assert.Equal(joins, answer);
        Assert.Equal(expected, groups.Of("c1"));
        Assert.Equal(joins, HubGroups.MayWatch(role));
    }

    [Fact]
    public async Task A_stranger_cannot_join_the_group_of_a_private_outing_by_guessing_its_id()
    {
        var groups = new HubGroupLog();
        var owner = Guid.NewGuid();
        var access = new FakeAccess((me, _) => me == owner ? OutingRole.Owner : OutingRole.None);

        Assert.False(await HubKit.Hub(new HubCaller("x", HubKit.Seeker(Guid.NewGuid())), groups).WatchOuting(Trip.ToString(), access, Open));
        Assert.True(await HubKit.Hub(new HubCaller("o", HubKit.Seeker(owner)), groups).WatchOuting(Trip.ToString(), access, Open));

        Assert.Empty(groups.Of("x"));
        Assert.Single(groups.Of("o"));
    }

    [Fact]
    public async Task A_non_seeker_and_a_bad_id_join_nothing_and_ask_nothing()
    {
        var groups = new HubGroupLog();
        var access = new FakeAccess((_, _) => OutingRole.Owner);

        Assert.False(await HubKit.Hub(new HubCaller("d", HubKit.Caller(Guid.NewGuid(), UserRoles.TaxiDriver)), groups).WatchOuting(Trip.ToString(), access, Open));
        Assert.False(await HubKit.Hub(new HubCaller("s", HubKit.Seeker(Guid.NewGuid())), groups).WatchOuting("not-a-guid", access, Open));

        Assert.Equal(0, access.Calls);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task Watching_twice_asks_once_and_unwatch_leaves()
    {
        var groups = new HubGroupLog();
        var access = new FakeAccess((_, _) => OutingRole.Joined);
        var caller = new HubCaller("c1", HubKit.Seeker(Guid.NewGuid()));
        var hub = HubKit.Hub(caller, groups);

        Assert.True(await hub.WatchOuting(Trip.ToString(), access, Open));
        Assert.True(await hub.WatchOuting(Trip.ToString(), access, Open));
        Assert.Equal(1, access.Calls);

        await hub.UnwatchOuting(Trip.ToString());
        Assert.Empty(groups.Of("c1"));

        Assert.True(await hub.WatchOuting(Trip.ToString(), access, Open));
        Assert.Equal(2, access.Calls);
    }

    [Fact]
    public async Task One_connection_watches_at_most_three_outings_and_the_oldest_goes()
    {
        var groups = new HubGroupLog();
        var access = new FakeAccess((_, _) => OutingRole.Joined);
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Guid.NewGuid())), groups);
        var trips = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();

        foreach (var trip in trips) Assert.True(await hub.WatchOuting(trip.ToString(), access, Open));

        Assert.Equal(trips.Skip(1).Select(OutingLive.WatchGroup).ToList(), groups.Of("c1"));
        Assert.Equal(3, HubGroups.MaxWatchedOutings);
    }

    // SEC-6: random ids in a loop cost a permit each, per USER (five sockets share it), before the access statement.
    [Fact]
    public async Task Over_the_watch_limit_nothing_is_asked_and_nothing_is_joined()
    {
        var groups = new HubGroupLog();
        var access = new FakeAccess((_, _) => OutingRole.Owner);
        var me = Guid.NewGuid();
        var limiter = new RecordingLimiter();
        limiter.Deny.Add(OutingRateLimits.WatchOuting(me).Key);

        Assert.False(await HubKit.Hub(new HubCaller("c1", HubKit.Seeker(me)), groups).WatchOuting(Guid.NewGuid().ToString(), access, limiter));
        Assert.False(await HubKit.Hub(new HubCaller("c2", HubKit.Seeker(me)), groups).WatchOuting(Guid.NewGuid().ToString(), access, limiter));

        Assert.Equal(0, access.Calls);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task Every_access_question_takes_one_permit_of_the_user_and_a_repeat_or_a_bad_id_takes_none()
    {
        var groups = new HubGroupLog();
        var me = Guid.NewGuid();
        var access = new FakeAccess((_, trip) => trip == Trip ? OutingRole.Joined : OutingRole.None);
        var limiter = new RecordingLimiter();
        var first = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(me)), groups);
        var second = HubKit.Hub(new HubCaller("c2", HubKit.Seeker(me)), groups);

        Assert.True(await first.WatchOuting(Trip.ToString(), access, limiter));
        Assert.True(await first.WatchOuting(Trip.ToString(), access, limiter));
        Assert.False(await first.WatchOuting("not-a-guid", access, limiter));
        Assert.False(await second.WatchOuting(Guid.NewGuid().ToString(), access, limiter));
        Assert.False(await second.WatchOuting(Guid.NewGuid().ToString(), access, limiter));

        var key = OutingRateLimits.WatchOuting(me).Key;
        Assert.Equal([key, key, key], limiter.Taken);
        Assert.Equal(3, access.Calls);
    }

    [Fact]
    public void The_watch_limit_is_60_a_minute_per_user_like_dm_read()
    {
        var me = Guid.NewGuid();
        var limit = OutingRateLimits.WatchOuting(me);
        Assert.Equal($"outing:watch:{me}", limit.Key);
        Assert.Equal(OutingRateLimits.DmRead(me).Max, limit.Max);
        Assert.Equal(60, limit.Max);
        Assert.Equal(TimeSpan.FromMinutes(1), limit.Window);
    }

    [Fact]
    public async Task A_removed_member_leaves_the_watch_group_on_every_socket_he_has()
    {
        var registry = new HubConnectionRegistry();
        var sink = new HubSendLog();
        var member = Guid.NewGuid();
        var other = Guid.NewGuid();
        var access = new FakeAccess((_, _) => OutingRole.Joined);
        foreach (var (conn, user) in new[] { ("m1", member), ("m2", member), ("o1", other) })
        {
            var caller = new HubCaller(conn, HubKit.Seeker(user));
            var hub = HubKit.Hub(caller, sink.GroupLog, registry);
            await hub.OnConnectedAsync();
            await hub.WatchOuting(Trip.ToString(), access, Open);
        }

        await new OutingWatch(registry, sink, NullLogger<OutingWatch>.Instance).EndAsync(member, Trip, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), sink.GroupLog.Of("m1"));
        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), sink.GroupLog.Of("m2"));
        Assert.Contains(OutingLive.WatchGroup(Trip), sink.GroupLog.Of("o1"));
    }

    [Fact]
    public async Task After_the_watch_ended_a_new_watch_asks_the_access_gate_again()
    {
        var registry = new HubConnectionRegistry();
        var sink = new HubSendLog();
        var member = Guid.NewGuid();
        var role = OutingRole.Joined;
        var access = new FakeAccess((_, _) => role);
        var caller = new HubCaller("m1", HubKit.Seeker(member));
        var hub = HubKit.Hub(caller, sink.GroupLog, registry);
        await hub.OnConnectedAsync();
        Assert.True(await hub.WatchOuting(Trip.ToString(), access, Open));

        role = OutingRole.None;
        await new OutingWatch(registry, sink, NullLogger<OutingWatch>.Instance).EndAsync(member, Trip, TestContext.Current.CancellationToken);

        Assert.False(await hub.WatchOuting(Trip.ToString(), access, Open));
        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), sink.GroupLog.Of("m1"));
    }

    [Fact]
    public void The_watch_seam_is_registered_for_the_membership_services()
    {
        var edge = RentNearBy.Tests.Outings.Edge.EdgeSources.Read("RentNearBy.Api", "Extensions", "EdgeExtensions.cs");
        Assert.Contains("services.AddSingleton<IOutingWatch, OutingWatch>();", edge);
    }
}
