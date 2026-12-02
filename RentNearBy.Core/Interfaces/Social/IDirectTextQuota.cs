using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Interfaces.Social;

// Taken = this message took a slot of the day. Held = this same client message already holds one (a retry or a parallel
// twin). Spent = the day's slots belong to other messages. Unknown = the counter store did not answer: the send decides
// under the sender lock with SpentInDbAsync. A Taken slot is confirmed there too: a text stored while the store was down
// has no member in it, so the store alone would grant a second one.
public enum DirectTextTake
{
    Taken,
    Held,
    Spent,
    Unknown,
}

public readonly record struct DirectTextSlot(DirectTextTake State, DateOnly Day)
{
    public DateTime ResetsAtUtc => DirectTextDay.ResetsAtUtc(Day);
}

public interface IDirectTextQuota
{
    Task<DirectTextSlot> TakeAsync(Guid userId, Guid clientMessageId, CancellationToken ct = default);

    Task ReleaseAsync(Guid userId, Guid clientMessageId, DateOnly day);

    // The lock state of the chat list and room: one counter read; the database only when the counter store is down.
    Task<bool> SpentAsync(Guid userId, CancellationToken ct = default);

    // Direct texts of the IST day stored for this sender, the given client message left out. Runs on the caller's transaction.
    Task<bool> SpentInDbAsync(Guid userId, Guid? exceptClientMessageId, CancellationToken ct = default);

    // Writes the client ids of today's stored direct texts into the counter store (idempotent, best effort): after an
    // outage the store answers Spent and Held again without the database. Call it outside a transaction.
    Task RestoreAsync(Guid userId, CancellationToken ct = default);

    DateTime ResetsAtUtc();
}
