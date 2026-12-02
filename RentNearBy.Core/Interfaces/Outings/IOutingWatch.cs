namespace RentNearBy.Core.Interfaces.Outings;

// The live watch group outing_{tripId} of the one socket. A member who leaves, is removed or is blocked stops
// watching in the same after-commit step that ends his membership.
public interface IOutingWatch
{
    Task EndAsync(Guid userId, Guid tripId, CancellationToken ct = default);
}
