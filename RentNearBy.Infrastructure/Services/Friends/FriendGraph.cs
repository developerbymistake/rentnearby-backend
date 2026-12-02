using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// ONE primary-key probe on Friendships (two rows per pair, so one direction is enough).
public sealed class FriendGraph(ApplicationDbContext db) : IFriendGraph
{
    internal static readonly string AreFriendsSql = $"""SELECT {FriendSql.AreFriends("@a", "@b")} AS "Value" """;

    public async Task<bool> AreFriendsAsync(Guid a, Guid b, CancellationToken ct = default)
    {
        if (a == b) return false;
        return (await db.Database.SqlQueryRaw<bool>(AreFriendsSql, FriendDb.Uuid("a", a), FriendDb.Uuid("b", b)).ToListAsync(ct))
            .FirstOrDefault();
    }
}
