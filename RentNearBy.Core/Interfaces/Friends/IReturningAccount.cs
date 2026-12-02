namespace RentNearBy.Core.Interfaces.Friends;

// ErrorType null = the account may go on. BrakeUntil = until when it cannot create a public outing, send a join or friend
// request or redeem a link (OutingLimits.ReturningAccountHours).
public sealed record ReturningAccountResult(string? ErrorType, DateTime? BrakeUntil)
{
    public static readonly ReturningAccountResult NotReturning = new(null, null);

    public bool Ok => ErrorType is null;
}

// A phone that deleted its account and comes back. Runs inside the onboarding transaction on the caller's scoped context,
// for a phone that has a DeletedAccountRecords row: gender and birth month / year must equal the record (else IdentityLocked),
// the hold is restored, one UserBlocks row per stored blocker and one Removed member row per banned live outing are re-created.
public interface IReturningAccount
{
    Task<ReturningAccountResult> ApplyAsync(Guid userId, string phone, CancellationToken ct = default);
}
