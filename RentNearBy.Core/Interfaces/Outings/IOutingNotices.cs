namespace RentNearBy.Core.Interfaces.Outings;

// Notices of an outing store ids only; when a person may no longer see the outing its notices are neutralised in the
// SAME transaction as the remove, block, hide or delete, on the caller's scoped context.
public interface IOutingNotices
{
    // userId null = every receiver of that outing (hide, delete). ONE statement.
    Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default);

    // The same for many outings, still ONE statement (account deletion of an owner or of a member).
    Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default);
}
