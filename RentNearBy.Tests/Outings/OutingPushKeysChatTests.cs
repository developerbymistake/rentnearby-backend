using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Outings;

public class OutingPushKeysChatTests
{
    private static readonly DateTime T = new(2026, 12, 6, 6, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public void SameBucketAndSameReadSeq_SameKey()
        => Assert.Equal(OutingPushKeys.Chat(Room, User, T, 5), OutingPushKeys.Chat(Room, User, T.AddSeconds(30), 5));

    [Fact]
    public void SameBucketAndAdvancedReadSeq_NewKey()
        => Assert.NotEqual(OutingPushKeys.Chat(Room, User, T, 5), OutingPushKeys.Chat(Room, User, T.AddSeconds(30), 9));

    [Fact]
    public void NextBucket_NewKey()
        => Assert.NotEqual(OutingPushKeys.Chat(Room, User, T, 5), OutingPushKeys.Chat(Room, User, T.AddSeconds(60), 5));

    [Fact]
    public void OtherRoomOrReceiver_NeverCollides()
    {
        var k = OutingPushKeys.Chat(Room, User, T, 5);
        Assert.NotEqual(k, OutingPushKeys.Chat(Guid.NewGuid(), User, T, 5));
        Assert.NotEqual(k, OutingPushKeys.Chat(Room, Guid.NewGuid(), T, 5));
    }

    [Fact]
    public void KeyFitsTheOutboxColumn_EvenWithMaxReadSeq()
        => Assert.True(OutingPushKeys.Chat(Room, User, T, long.MaxValue).Length <= 120);

#pragma warning disable CS0618
    [Fact]
    public void OldOverload_KeepsTheOldFormat()
        => Assert.Equal($"chat:{Room:N}:{User:N}:{OutingPushKeys.Bucket(T, 60)}", OutingPushKeys.Chat(Room, User, T));
#pragma warning restore CS0618
}
