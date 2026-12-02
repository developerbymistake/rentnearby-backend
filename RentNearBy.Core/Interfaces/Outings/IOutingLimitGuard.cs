namespace RentNearBy.Core.Interfaces.Outings;

// ErrorType = PlusRequired | PlanLimitReached | EventLimitReached; Data = the wire data of that type (LimitData for the two limits).
public sealed record OutingLimitRefusal(string ErrorType, object Data);

// Create enforcement. Runs INSIDE the create transaction, before the insert, on the caller's scoped context:
// trip-slots advisory lock -> limits read fresh AFTER the lock -> women-only needs the Plus key -> index-only count of the
// owner's OPEN outings of that kind (used >= limit refuses). The creator-gender rule (OutingGenderRule) and the replay of a
// known clientTripId are answered by the caller BEFORE this guard. Null = the outing may be created.
public interface IOutingLimitGuard
{
    // kind = OutingKinds.Plan | Event (stored code); joinGender = JoinGenders code.
    Task<OutingLimitRefusal?> RefusalUnderLockAsync(Guid userId, string kind, string joinGender, CancellationToken ct = default);
}
