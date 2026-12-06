using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Social.Chat;

// One send touching many members publishes several bounded messages, never one huge one; a failing publish does not lose the rest.
[Collection(ChatProcessStateCollection.Name)]
public class UnreadSignalChunkTests
{
    private static RedisUnreadInvalidationSignal Signal(Action<string> send)
        => new("localhost:1", "t", NullLogger<RedisUnreadInvalidationSignal>.Instance) { SendOverride = send };

    private static List<Guid> Users(int n) => Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();

    [Theory]
    [InlineData(1, 1)]
    [InlineData(500, 1)]
    [InlineData(501, 2)]
    [InlineData(1201, 3)]
    public void A_send_is_split_into_messages_of_at_most_500_ids_and_loses_none(int count, int messages)
    {
        var users = Users(count);
        var sent = new List<string>();

        Signal(sent.Add).Publish(users);

        Assert.Equal(messages, sent.Count);
        var back = new List<Guid>();
        foreach (var m in sent)
        {
            Assert.True(UnreadSignalMessage.TryDecode(m, out _, out var ids));
            Assert.InRange(ids.Count, 1, UnreadSignalMessage.MaxUsersPerMessage);
            Assert.True(m.Length <= 40 + UnreadSignalMessage.MaxUsersPerMessage * 33);
            back.AddRange(ids);
        }
        Assert.Equal(users, back);
    }

    [Fact]
    public void A_publish_that_throws_does_not_stop_the_next_chunk_and_never_reaches_the_caller()
    {
        var users = Users(1100);
        var calls = 0;
        var sent = new List<string>();

        Signal(m => { if (calls++ == 0) throw new TimeoutException(); sent.Add(m); }).Publish(users);

        Assert.Equal(3, calls);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public void With_no_users_or_no_connection_nothing_is_sent_and_nothing_throws()
    {
        var sent = new List<string>();
        Signal(sent.Add).Publish([]);
        new RedisUnreadInvalidationSignal("localhost:1", "t", NullLogger<RedisUnreadInvalidationSignal>.Instance).Publish(Users(3));
        Assert.Empty(sent);
    }
}
