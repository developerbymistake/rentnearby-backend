using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Core;

// IOutingAccess decides from one facts row (ARCHITECTURE 5.17 with the friends row, RC-4). None = 404 everywhere.
public class OutingAccessDecideTests
{
    private static OutingAccessFacts Facts(string visibility = OutingVisibilities.Public, bool owner = false, bool joined = false,
        bool invitee = false, bool friend = false, bool livePublic = true, bool hidden = false, bool locked = false,
        string state = OutingStates.Active, bool notBlocked = true, bool noBlockWithMembers = true, bool ownerActive = true,
        bool tombstone = false) => new()
    {
        OwnerUserId = tombstone ? null : Guid.NewGuid(),
        Visibility = visibility, State = state, Hidden = hidden, Locked = locked, LivePublic = livePublic, IsOwner = owner,
        IsJoined = joined, IsInvitee = invitee, FriendOfOwner = friend, NotBlocked = notBlocked,
        NoBlockWithMembers = noBlockWithMembers, OwnerActive = ownerActive,
    };

    [Fact]
    public void No_row_or_tombstone_is_not_visible()
    {
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(null).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(owner: true, state: OutingStates.Deleted)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(tombstone: true)).Role);
    }

    [Theory]
    [InlineData(OutingVisibilities.Public)]
    [InlineData(OutingVisibilities.Friends)]
    [InlineData(OutingVisibilities.InviteOnly)]
    public void Owner_and_joined_read_every_visibility_even_hidden_or_locked(string visibility)
    {
        Assert.Equal(OutingRole.Owner, OutingAccessGate.Decide(Facts(visibility, owner: true, hidden: true, locked: true, livePublic: false)).Role);
        Assert.Equal(OutingRole.Joined, OutingAccessGate.Decide(Facts(visibility, joined: true, hidden: true, livePublic: false)).Role);
    }

    [Fact]
    public void A_member_stays_a_member_after_an_unfriend_and_with_a_member_block()
        => Assert.Equal(OutingRole.Joined,
            OutingAccessGate.Decide(Facts(OutingVisibilities.Friends, joined: true, friend: false, noBlockWithMembers: false)).Role);

    [Fact]
    public void Invitee_reads_unless_hidden_blocked_or_owner_gone()
    {
        Assert.Equal(OutingRole.Invitee, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly, invitee: true)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly, invitee: true, hidden: true)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly, invitee: true, notBlocked: false)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly, invitee: true, ownerActive: false)).Role);
    }

    [Fact]
    public void Stranger_sees_only_a_live_public_outing()
    {
        Assert.Equal(OutingRole.Visitor, OutingAccessGate.Decide(Facts(OutingVisibilities.Public)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.Public, livePublic: false)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.Friends)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly)).Role);
    }

    [Fact]
    public void Friend_of_the_owner_is_a_visitor_on_friends_and_public_and_nothing_on_private()
    {
        var friends = OutingAccessGate.Decide(Facts(OutingVisibilities.Friends, friend: true, livePublic: false));
        Assert.Equal(OutingRole.Visitor, friends.Role);
        Assert.True(friends.FriendOfOwner);
        Assert.Equal(OutingRole.Visitor, OutingAccessGate.Decide(Facts(OutingVisibilities.Public, friend: true)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.InviteOnly, friend: true)).Role);
    }

    [Fact]
    public void A_block_with_the_owner_or_any_member_hides_the_outing_from_a_visitor()
    {
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(notBlocked: false)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(noBlockWithMembers: false)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.Friends, friend: true, notBlocked: false)).Role);
    }

    [Fact]
    public void Hidden_outing_is_404_for_everyone_but_owner_and_members()
    {
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(hidden: true)).Role);
        Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(OutingVisibilities.Friends, friend: true, hidden: true)).Role);
    }

    [Fact]
    public void Inactive_owner_hides_the_outing_from_visitors()
        => Assert.Equal(OutingRole.None, OutingAccessGate.Decide(Facts(ownerActive: false)).Role);

    // The decision agrees with the pure matrix for every caller and visibility (no route class is read twice).
    [Theory]
    [InlineData(OutingVisibilities.Public)]
    [InlineData(OutingVisibilities.Friends)]
    [InlineData(OutingVisibilities.InviteOnly)]
    public void Decide_agrees_with_the_matrix(string visibility)
    {
        foreach (var caller in Enum.GetValues<OutingCaller>())
        {
            var f = caller switch
            {
                OutingCaller.Owner => Facts(visibility, owner: true),
                OutingCaller.Joined => Facts(visibility, joined: true),
                OutingCaller.Invitee => Facts(visibility, invitee: true),
                OutingCaller.Friend => Facts(visibility, friend: true),
                _ => Facts(visibility),
            };
            Assert.Equal(OutingAccessMatrix.RoleOf(caller, visibility), OutingAccessGate.Decide(f).Role);
        }
    }

    [Fact]
    public void Facts_sql_uses_only_the_shared_fragments()
    {
        var sql = OutingAccessGate.FactsColumns;
        Assert.Contains(OutingSql.LivePublic("t"), sql);
        Assert.Contains(OutingSql.NotBlocked("t", "@me"), sql);
        Assert.Contains(OutingSql.NoBlockWithMembers("t", "@me"), sql);
        Assert.Contains(OutingSql.IsInvitee("t", "@me"), sql);
        Assert.DoesNotContain("IsPublic", sql);
    }
}
