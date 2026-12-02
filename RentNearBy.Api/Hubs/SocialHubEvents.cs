using Microsoft.AspNetCore.SignalR;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Api.Hubs;

// Sends the social chat events to the dm_{userId} groups. Events of one flush that share the event name and the SAME payload
// object go out as ONE Clients.Groups(list) call (a 51-member trip line = 1 call); the rest one call each. Best effort, never
// throws. Called only by the SocialFlushQueue drain, never on the request path.
public sealed class SocialHubEvents(IHubContext<ChatHub> hub, ILogger<SocialHubEvents> logger)
{
    public sealed record Batch(string Event, object Payload, IReadOnlyList<string> Groups);

    public static List<Batch> Group(IReadOnlyCollection<SocialHubEvent> events)
        => events
            .GroupBy(e => (e.Event, Payload: new PayloadKey(e.Payload)))
            .Select(g => new Batch(g.Key.Event, g.Key.Payload.Value, g.Select(e => SocialHubEventNames.Group(e.UserId)).Distinct().ToList()))
            .ToList();

    public async Task SendNowAsync(IReadOnlyCollection<SocialHubEvent> events)
    {
        foreach (var batch in Group(events)) // batch-loop: one SignalR call per (event, payload)
        {
            try
            {
                await hub.Clients.Groups(batch.Groups).SendAsync(batch.Event, batch.Payload);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "social.hub.send_failed {Event}", batch.Event);
            }
        }
    }

    // Reference identity: producers build one payload per message and hand the same object to every member.
    private readonly struct PayloadKey(object value) : IEquatable<PayloadKey>
    {
        public object Value { get; } = value;

        public bool Equals(PayloadKey other) => ReferenceEquals(Value, other.Value);

        public override bool Equals(object? obj) => obj is PayloadKey k && Equals(k);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Value);
    }
}

// Contract 3.1: ends the ChatHub sockets of a user after a logout, role change, admin pause or account deletion.
public sealed class HubSessionRevoker(HubConnectionRegistry registry, IHubContext<ChatHub> hub, ILogger<HubSessionRevoker> logger) : IHubSessionRevoker
{
    public async Task RevokeAsync(Guid userId, string reason)
    {
        foreach (var context in registry.Of(userId)) // batch-loop: one call per live connection of this user
        {
            try
            {
                await hub.Clients.Client(context.ConnectionId).SendAsync(SocialHubEventNames.SessionEnded, new { reason });
                context.Abort();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "social.hub.revoke_failed {UserId}", userId);
            }
        }
    }
}
