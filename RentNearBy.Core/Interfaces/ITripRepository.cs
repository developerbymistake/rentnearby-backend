using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Interfaces;

// Entity reads of Trips for the kept trip-execution paths (shortlist, problem, mute, journeys) and the date reminders.
// Plans and events are created, edited and listed by OutingService / OutingReader, not here.
public interface ITripRepository : IRepository<Trip>
{
    // Tracked (mute); a tombstone is never returned.
    Task<Trip?> GetByIdForOwnerAsync(Guid id, Guid ownerUserId);
    // AsNoTracking; an active exact plan, not muted, with StartDate in startsIn (d3 key not logged) or in startsToday
    // (d0 key not logged). Keyset by Id; Next = null when exhausted.
    Task<(IReadOnlyList<Trip> Items, Guid? Next)> GetDateReminderCandidatesAsync(DateOnly[] startsIn, DateOnly[] startsToday, Guid? after, int take);
    // AsNoTracking; the caller's trips among ids (one query), tombstones left out.
    Task<List<Trip>> GetByIdsForOwnerAsync(IReadOnlyCollection<Guid> ids, Guid ownerUserId);
}
