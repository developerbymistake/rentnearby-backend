using System.Text.Json;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Outings;

// Owner order 2026-12-05: unlike other outing pushes this one names the place (plan, ride destination) or the title (event); the recipient is a
// friend who can open it. The creator is still named by first name only.
public static class FriendPostPushCopy
{
    public static readonly TimeSpan Life = TimeSpan.FromHours(24);

    public static string Key(Guid creatorId, Guid recipientId, DateOnly dayIst) => $"friendnew:{creatorId:N}:{recipientId:N}:{dayIst:yyyyMMdd}";

    public static PushSpec Posted(
        Guid recipientId, Guid creatorId, Guid tripId, string kind, string? creatorName, DateOnly dayIst, string? place, string? title)
    {
        var first = OutingPushCopy.First(creatorName);
        var isEvent = kind == OutingKinds.Event;
        var named = (isEvent ? title : place)?.Trim();
        var (heading, body) = kind switch
        {
            OutingKinds.Event => ($"New event from {first}",
                string.IsNullOrEmpty(named) ? $"{first} created a new event." : $"{first} created an event: {named}."),
            OutingKinds.Ride => ($"New ride from {first}",
                string.IsNullOrEmpty(named) ? $"{first} is planning a new bike ride." : $"{first} is planning a bike ride to {named}."),
            _ => ($"New trip from {first}",
                string.IsNullOrEmpty(named) ? $"{first} is planning a new trip." : $"{first} is planning a trip to {named}."),
        };
        return new(
            recipientId, NotificationTypes.FriendNewOuting, Key(creatorId, recipientId, dayIst),
            heading,
            body,
            OutingRoutes.Outing, JsonSerializer.Serialize(new Dictionary<string, string> { ["tripId"] = tripId.ToString() }),
            $"friendnew:{tripId:N}", Expires: Life);
    }
}
