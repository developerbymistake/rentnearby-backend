using Microsoft.EntityFrameworkCore;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Notifications;

// InboxPush.Stage only adds to the context, so no database is needed.
public class InboxPushStageTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Taxi = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);

    private static NotificationEvent Event() => InboxPushCopy.TaxiRemoved(User, Taxi).ToEvent(Now);

    [Fact]
    public void Stage_adds_the_inbox_row_and_one_push()
    {
        using var db = Db();
        var n = Event();
        var message = InboxPush.Stage(db, n, Now);

        Assert.Equal($"ev:{n.Id:N}", message!.Key);
        Assert.Equal(Now, message.NextAttemptAt);
        Assert.Single(db.ChangeTracker.Entries<NotificationEvent>());
        Assert.Single(db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Fact]
    public void An_empty_token_copy_writes_the_inbox_row_only()
    {
        using var db = Db();
        Assert.Null(InboxPush.Stage(db, Event(), Now, targetTokens: []));

        Assert.Single(db.ChangeTracker.Entries<NotificationEvent>());
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Fact]
    public void A_token_copy_is_written_into_the_payload()
    {
        using var db = Db();
        var message = InboxPush.Stage(db, Event(), Now, targetTokens: ["tok-1"]);

        Assert.Contains("\"targetTokens\":[\"tok-1\"]", message!.Payload);
    }
}
