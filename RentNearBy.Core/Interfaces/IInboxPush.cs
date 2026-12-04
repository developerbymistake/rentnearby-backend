using RentNearBy.Core.Models;

namespace RentNearBy.Core.Interfaces;

// Inbox row + rnb.push outbox row written together on the caller's context and transaction.
public interface IInboxPush
{
    // One statement, run at once (call it inside the cause's transaction). A key that already has its inbox row writes nothing.
    // Returns the number of new pushes.
    Task<int> StageOnceAsync(IReadOnlyCollection<InboxPushSpec> rows, CancellationToken ct = default);

    // After the commit: wakes the outbox relay.
    void Wake();
}
