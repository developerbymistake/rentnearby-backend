using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

public sealed class AdminSessionLiveness(ApplicationDbContext db) : IAdminSessionLiveness
{
    public async Task<IReadOnlySet<Guid>> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
    {
        var inactive = new HashSet<Guid>();
        foreach (var batch in sessionIds.Chunk(SessionCache.LookupBatch)) // batch-loop: one statement per LookupBatch ids
        {
            var ids = batch;
            var active = await db.AdminSessions.AsNoTracking().Where(s => ids.Contains(s.Id) && s.IsActive && s.ExpiresAt > DateTime.UtcNow)
                .Select(s => s.Id).ToListAsync(ct);
            inactive.UnionWith(batch.Except(active));
        }
        return inactive;
    }
}
