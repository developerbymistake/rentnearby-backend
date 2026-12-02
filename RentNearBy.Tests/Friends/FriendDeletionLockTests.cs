using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Friends;

// Account deletion takes the friend pair locks before the Users row lock (one lock order).
public class FriendDeletionLockTests
{
    [Fact]
    public void Partners_are_friends_and_open_requests_both_ways()
    {
        var sql = FriendAccountDeletion.PartnersSql;
        Assert.Contains("FROM \"Friendships\" f WHERE f.\"UserId\" = @me", sql);
        Assert.Contains("r.\"FromUserId\" = @me AND r.\"Status\" = 'Pending'", sql);
        Assert.Contains("r.\"ToUserId\" = @me AND r.\"Status\" = 'Pending'", sql);
        Assert.DoesNotContain("FOR UPDATE", sql);
        Assert.DoesNotContain("\"Buddies\"", sql);
    }

    [Fact]
    public void Friend_deletion_runs_before_the_outing_tombstone_which_runs_after_trip_sharing()
    {
        var friends = new FriendAccountDeletion(null!).Order;
        var outings = new OutingDeletionParticipant(null!, null!, null!, null!, null!).Order;
        Assert.Equal(20, friends);
        Assert.True(outings > 30);
    }

    [Fact]
    public async Task Participants_without_locks_keep_the_default_no_op()
    {
        IAccountDeletionParticipant p = new NoLocks();
        await p.LockAsync(Guid.NewGuid());
    }

    private sealed class NoLocks : IAccountDeletionParticipant
    {
        public int Order => 99;
        public Task<IReadOnlyList<AccountDeletionBlock>> CheckAsync(Guid userId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AccountDeletionBlock>>([]);
        public Task OnDeletingAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task AfterCommitAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
