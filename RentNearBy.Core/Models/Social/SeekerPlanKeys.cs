namespace RentNearBy.Core.Models.Social;

// PlanFeatures keys of the Seeker plans. Not part of PlanFeatureKeys / PlanKeyCatalog (listing keys).
public static class SeekerPlanKeys
{
    // Owned OPEN plans / events / bike rides at one time (active and not locked). Joined outings never count.
    public const string Plans = "SeekerPlans";
    public const string Events = "SeekerEvents";
    public const string Rides = "SeekerRides";
    // Friend requests sent per rolling 24 h (counted in SQL from FriendRequests.CreatedAt).
    public const string FriendRequestsPerDay = "SeekerFriendRequestsPerDay";
    // Waiting join requests of the requester at one time.
    public const string OpenJoinRequests = "SeekerOpenJoinRequests";
    // New chats with non-friends per rolling 24 h.
    public const string NewChatsPerDay = "SeekerNewChatsPerDay";
    public const string GenderOnlyTrips = "SeekerGenderOnlyTrips";
    public const string NearMe = "SeekerNearMe";
    // Events of another city than the stored event city.
    public const string TravelMode = "SeekerTravelMode";
    // Who viewed my profile (people, not only the count).
    public const string ProfileViews = "SeekerProfileViews";
    // Sending in a trip group chat (Free 0: one message per room, Plus 1); reading, membership and pushes do not need it.
    public const string GroupChat = "SeekerGroupChat";
    // Everyone going to a city and the extra people filters (Free 0: the first few people and a count).
    public const string PeopleSearch = "SeekerPeopleSearch";

    public static readonly IReadOnlyList<string> All =
        [Plans, Events, Rides, FriendRequestsPerDay, OpenJoinRequests, NewChatsPerDay, GenderOnlyTrips, NearMe, TravelMode, ProfileViews, GroupChat,
         PeopleSearch];

    private static readonly Dictionary<string, (int Free, int Plus)> Seeds = new()
    {
        [Plans] = (3, 6),
        [Events] = (3, 6),
        [Rides] = (3, 6),
        [FriendRequestsPerDay] = (2, 10),
        [OpenJoinRequests] = (3, 10),
        [NewChatsPerDay] = (3, 10),
        [GenderOnlyTrips] = (0, 1),
        [NearMe] = (0, 1),
        [TravelMode] = (0, 1),
        [ProfileViews] = (0, 1),
        [GroupChat] = (0, 1),
        [PeopleSearch] = (0, 1),
    };

    // Wire strings that must not come back.
    public static readonly IReadOnlyList<string> Removed =
        ["SeekerActiveTrips", "SeekerPublicTrips", "SeekerJoinRequests" + "PerMonth", "SeekerNewChats" + "PerMonth"];

    public static int FreeDefault(string key) => Seeds.TryGetValue(key, out var v) ? v.Free : 0;

    public static int PlusDefault(string key) => Seeds.TryGetValue(key, out var v) ? v.Plus : 0;
}

// Seeded Seeker plans: stable ids, Play product and the ONE price (1 month).
public static class SeekerPlanSeed
{
    public static readonly Guid FreePlanId = new("b1000000-0000-0000-0000-000000000501");
    public static readonly Guid PlusPlanId = new("b1000000-0000-0000-0000-000000000502");
    public static readonly Guid Price1mId = new("b2000000-0000-0000-0000-000000000501");
    public const string FreeCode = "SEEKER_FREE";
    public const string PlusCode = "SEEKER_PLUS";
    public const string PlusName = "Bakhli Plus";
    public const string PlusTagline = "More plans and events";
    public const string PlayProductId = "seeker_plus";
    public const string PlayBasePlanId = "cycle-1m";
    public const int CycleMonths = 1;
    public const int Price1m = 200;
}
