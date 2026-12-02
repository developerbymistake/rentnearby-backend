using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// The two relationship tables have ONE spelling: the FriendSql constants, which equal the EF table names.
public class FriendSqlTableNameTests
{
    [Fact]
    public void FriendSql_TableNames_EqualTheModel()
    {
        Assert.Equal("Friendships", FriendSql.FriendshipsTable);
        Assert.Equal("FriendRequests", FriendSql.FriendRequestsTable);
        Assert.Equal(FriendSql.FriendshipsTable, OutingModel.Entity<Friendship>().GetTableName());
        Assert.Equal(FriendSql.FriendRequestsTable, OutingModel.Entity<FriendRequest>().GetTableName());
        Assert.Equal("\"Friendships\"", FriendSql.Friendships);
        Assert.Equal("\"FriendRequests\"", FriendSql.FriendRequests);
        Assert.Equal("EXISTS (SELECT 1 FROM \"Friendships\" fs WHERE fs.\"UserId\" = @a AND fs.\"FriendUserId\" = @b)", FriendSql.AreFriends("@a", "@b"));
    }

    // The old table literals are gone from the files this lane owns (the other holders are listed in build/seams.md).
    [Fact]
    public void OldTableLiterals_AreGoneFromTheModelFiles()
    {
        foreach (var (path, text) in OutingModel.Sources("RentNearBy.Infrastructure", "Data")
                     .Concat(OutingModel.Sources("RentNearBy.Core", "Entities"))
                     .Concat(OutingModel.Sources("RentNearBy.Core", "Models", "Owner"))
                     .Concat(OutingModel.Sources("RentNearBy.Core", "Models", "Friends")))
        {
            Assert.False(text.Contains("\"Buddies\""), path);
            Assert.False(text.Contains("\"BuddyRequests\""), path);
        }
    }
}
