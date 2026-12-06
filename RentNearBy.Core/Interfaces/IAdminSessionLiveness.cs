namespace RentNearBy.Core.Interfaces;

// The sweep of live admin sockets. Admin sessions live in AdminSessions (never in the user session cache) and every admin request
// reads them directly, so this reads the same store: no cache layer to trust.
public interface IAdminSessionLiveness
{
    // Of these admin session ids, the ones that are NOT active (revoked, logged out, expired, unknown): one `= ANY(@ids)` statement per
    // batch. A failed lookup throws and the caller closes nothing.
    Task<IReadOnlySet<Guid>> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default);
}
