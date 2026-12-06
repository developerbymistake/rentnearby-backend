namespace RentNearBy.Core.Interfaces;

// The session check of every request. Key sess:{sessionId} = the live role id of the session's user, TTL 60 s.
// A miss, an open breaker or no Redis reads the database (one statement). A session that is not active is never cached.
public interface ISessionCache
{
    // The live role of an ACTIVE user session; null = not active (revoked, expired, unknown).
    Task<Guid?> GetAsync(Guid sessionId, CancellationToken ct = default);

    // Of these session ids, the ones that are NOT active (the sweep of live sockets). Cache hits first (one multi-key read per batch),
    // the misses in one `= ANY(@ids)` statement per batch. null = the cache layer is unhealthy and nothing can be said: the caller
    // changes nothing. A session that is active is never reported.
    Task<IReadOnlySet<Guid>?> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default);

    Task RemoveAsync(Guid sessionId, CancellationToken ct = default);

    // Every cached session of the user: logout, role change, admin pause, account deletion (after commit).
    Task RemoveUserAsync(Guid userId, CancellationToken ct = default);
}
