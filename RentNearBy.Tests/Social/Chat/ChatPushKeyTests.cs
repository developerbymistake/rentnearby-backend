using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using Xunit;

namespace RentNearBy.Tests.Social.Chat;

public class ChatPushKeyTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Direct_and_group_keys_never_collide_and_stay_within_120()
    {
        var room = Guid.NewGuid();
        var user = Guid.NewGuid();
        foreach (var seq in new long[] { 0, 1, 99, long.MaxValue })
        {
            var direct = OutingPushKeys.Chat(room, user, Now, seq);
            var group = OutingPushKeys.ChatByRead(room, user, seq, Now);
            Assert.NotEqual(direct, group);
            Assert.True(direct.Length <= 120 && group.Length <= 120);
        }
    }

    [Fact]
    public void Direct_key_changes_with_the_read_floor_and_the_minute_group_key_with_the_ten_minutes()
    {
        var room = Guid.NewGuid();
        var user = Guid.NewGuid();
        Assert.Equal(OutingPushKeys.Chat(room, user, Now, 4), OutingPushKeys.Chat(room, user, Now.AddSeconds(59), 4));
        Assert.NotEqual(OutingPushKeys.Chat(room, user, Now, 4), OutingPushKeys.Chat(room, user, Now, 5));
        Assert.NotEqual(OutingPushKeys.Chat(room, user, Now, 4), OutingPushKeys.Chat(room, user, Now.AddSeconds(60), 4));
        Assert.Equal(OutingPushKeys.ChatByRead(room, user, 4, Now), OutingPushKeys.ChatByRead(room, user, 4, Now.AddSeconds(599)));
        Assert.NotEqual(OutingPushKeys.ChatByRead(room, user, 4, Now), OutingPushKeys.ChatByRead(room, user, 4, Now.AddSeconds(600)));
        Assert.NotEqual(OutingPushKeys.ChatByRead(room, user, 4, Now), OutingPushKeys.ChatByRead(room, user, 5, Now));
    }

    [Fact]
    public void Group_push_title_is_trimmed_and_falls_back_when_blank_and_the_tag_is_the_room()
    {
        var room = Guid.NewGuid();
        var user = Guid.NewGuid();
        Assert.Equal("Goa trip", OutingPushCopy.ChatMessage(user, room, "Ravi K", "  Goa trip ", 1, Now).Title);
        Assert.Equal("New message", OutingPushCopy.ChatMessage(user, room, "Ravi", null, 1, Now).Title);
        Assert.Equal("New message", OutingPushCopy.ChatMessage(user, room, "Ravi", "   ", 1, Now).Title);
        var direct = SocialPushCopy.DirectMessage(user, room, null, 1, Now);
        Assert.Equal($"dm:{room:N}", direct.Tag);
    }
}
