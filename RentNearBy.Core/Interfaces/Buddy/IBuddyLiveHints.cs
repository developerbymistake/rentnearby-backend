namespace RentNearBy.Core.Interfaces.Buddy;

// Hints only (ids, never data), best effort, never throws; all on the one ChatHub socket. The app refetches over REST.
public interface IBuddyLiveHints
{
    Task TripViewChangedAsync(Guid tripId, IReadOnlyCollection<Guid> userIds);

    Task TripExpensesChangedAsync(Guid tripId, long balancesVersion, IReadOnlyCollection<Guid> userIds);

    // An expense request changed: the same event without balancesVersion (the ledger did not move), so the app always refetches.
    Task TripExpenseRequestsChangedAsync(Guid tripId, IReadOnlyCollection<Guid> userIds);

    // PlanChanged {tripId, scope} to the named users: a trip scope (requests, members) or, with tripId null, a user scope
    // (OutingLive.Friends, FriendRequests, Limits). Not coalesced: each one names a change those few users must not miss.
    Task PlanChangedAsync(Guid? tripId, string scope, IReadOnlyCollection<Guid> userIds);

    // PlanChanged {tripId, scope} to the outing_{tripId} watch group only (page, places). Coalesced per (trip, scope) for 5 s
    // (LiveHintGate): the first hint of a window goes out, the app refetches with a trailing debounce.
    Task PlanWatchersAsync(Guid tripId, string scope);

    // SocialChanged {scope} (scope = SocialLiveScopes).
    Task SocialChangedAsync(string scope, IReadOnlyCollection<Guid> userIds);
}
