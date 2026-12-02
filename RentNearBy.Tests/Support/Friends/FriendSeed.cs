using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Support.Friends;

// Seed rows of the friend graph for integration tests (plain context). Fresh ids every call.
public static class FriendSeed
{
    // Both rows of every pair; the stored FriendCount of each profile that exists is raised with them.
    public static async Task FriendsAsync(ApplicationDbContext db, Guid a, IEnumerable<Guid> others, bool seen = true)
    {
        var now = DateTime.UtcNow;
        var list = others.ToList();
        foreach (var b in list)
        {
            var pair = OutingRows.Friends(a, b, now);
            if (!seen)
                foreach (var row in pair) row.SeenAt = null;
            db.Set<Friendship>().AddRange(pair);
        }
        await db.SaveChangesAsync();
        await db.Set<UserProfile>().Where(p => p.UserId == a)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.FriendCount, p => p.FriendCount + list.Count));
        await db.Set<UserProfile>().Where(p => list.Contains(p.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.FriendCount, p => p.FriendCount + 1));
    }

    public static async Task<List<Guid>> RequestsAsync(
        ApplicationDbContext db, Guid from, IEnumerable<Guid> to, string status = FriendRequestStatuses.Pending, TimeSpan? age = null)
    {
        var created = DateTime.UtcNow - (age ?? TimeSpan.Zero);
        var ids = new List<Guid>();
        foreach (var t in to)
        {
            var row = OutingRows.FriendRequest(from, t, status, created);
            db.Set<FriendRequest>().Add(row);
            ids.Add(row.Id);
        }
        await db.SaveChangesAsync();
        return ids;
    }
}
