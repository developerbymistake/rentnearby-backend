namespace RentNearBy.Core.Interfaces.Social;

// One hub event for one user (always sent to the user's dm_{userId} group of the ChatHub). Ordering is per receiving user
// (the dispatcher shards by UserId); RoomKey is informational only and never changes the shard.
public sealed record SocialHubEvent(Guid UserId, string Event, object Payload, Guid? RoomKey = null);

// Sends social chat events after commit. Best effort, never throws. Events are hints: a lost one is healed by the client sync.
public interface ISocialRealtime
{
    Task SendAsync(IReadOnlyCollection<SocialHubEvent> events);
}
