using System.Reflection;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

// The partial files of SocialChatService have no defined static-initializer order: no static field may read another file's static field.
public class SocialChatStaticInitTests
{
    [Fact]
    public void The_room_list_sql_carries_the_trip_read_only_check()
    {
        Assert.Contains("EXISTS", SocialChatService.RoomSelect);
        Assert.Contains("\"ReadOnly\"", SocialChatService.RoomSelect);
    }

    [Fact]
    public void The_shared_sql_fragments_are_computed_not_stored_in_a_static_field()
    {
        var prop = typeof(SocialChatService).GetProperty(nameof(SocialChatService.TripReadOnlySql), BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(prop);
        Assert.Null(typeof(SocialChatService).GetField(nameof(SocialChatService.TripReadOnlySql), BindingFlags.Public | BindingFlags.Static));
        Assert.Contains("EXISTS", SocialChatService.TripReadOnlySql);
    }
}
