using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class DeviceTokenRepository(ApplicationDbContext context) : IDeviceTokenRepository
{
    public async Task UpsertAsync(Guid userId, string token)
    {
        var staleOwners = await context.DeviceTokens
            .Where(d => d.Token == token && d.UserId != userId && d.IsValid)
            .ToListAsync();
        foreach (var stale in staleOwners)
        {
            stale.IsValid = false;
            stale.UpdatedAt = DateTime.UtcNow;
        }

        var existing = await context.DeviceTokens
            .FirstOrDefaultAsync(d => d.Token == token && d.UserId == userId);

        if (existing != null)
        {
            existing.IsValid = true;
            existing.UpdatedAt = DateTime.UtcNow;
            return;
        }

        await context.DeviceTokens.AddAsync(new DeviceToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Token = token,
            IsValid = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
    }

    public async Task<IEnumerable<DeviceToken>> GetValidByUserIdAsync(Guid userId)
        => await context.DeviceTokens
            .Where(d => d.UserId == userId && d.IsValid)
            .AsNoTracking()
            .ToListAsync();

    public async Task MarkInvalidAsync(string token)
    {
        // One row per (token, user): a shared device holds several, and a dead token is dead for every one of them.
        var rows = await context.DeviceTokens
            .Where(d => d.Token == token && d.IsValid)
            .ToListAsync();
        var now = DateTime.UtcNow;
        foreach (var entity in rows)
        {
            entity.IsValid = false;
            entity.UpdatedAt = now;
        }
    }

    public async Task DeleteByUserIdAsync(Guid userId)
        => await context.DeviceTokens
            .Where(d => d.UserId == userId)
            .ExecuteDeleteAsync();

    public async Task DeleteForUserAsync(Guid userId, string token)
        => await context.DeviceTokens
            .Where(d => d.UserId == userId && d.Token == token)
            .ExecuteDeleteAsync();

    public async Task<int> GetValidTokenUserCountAsync()
        => await context.DeviceTokens
            .Where(d => d.IsValid)
            .Select(d => d.UserId)
            .Distinct()
            .CountAsync();

    public async Task<IReadOnlyList<Guid>> GetValidTokenUserIdsAfterAsync(Guid? afterUserId, int limit)
        => await context.DeviceTokens
            .Where(d => d.IsValid && (afterUserId == null || d.UserId > afterUserId.Value))
            .Select(d => d.UserId)
            .Distinct()
            .OrderBy(id => id)
            .Take(limit)
            .ToListAsync();

    public async Task<IReadOnlyList<(Guid Id, string Token)>> GetValidTokensByRoleAfterAsync(Guid roleId, Guid? afterId, int limit)
    {
        var rows = await context.DeviceTokens
            .AsNoTracking()
            .Where(d => d.IsValid && d.User.RoleId == roleId && d.User.IsActive)
            .Where(d => afterId == null || d.Id > afterId.Value)
            .OrderBy(d => d.Id)
            .Take(limit)
            .Select(d => new { d.Id, d.Token })
            .ToListAsync();

        return rows.Select(r => (r.Id, r.Token)).ToList();
    }

    // Batch push delivery: every valid token of many users in one query (UserId = ANY).
    public async Task<IReadOnlyList<(Guid UserId, string Token)>> GetValidByUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        if (userIds.Count == 0) return [];
        var ids = userIds as Guid[] ?? userIds.ToArray();
        var rows = await context.DeviceTokens
            .AsNoTracking()
            .Where(d => d.IsValid && ids.Contains(d.UserId))
            .Select(d => new { d.UserId, d.Token })
            .ToListAsync(ct);
        return rows.Select(r => (r.UserId, r.Token)).ToList();
    }

    // One UPDATE for every dead token of a delivery batch.
    public async Task<int> MarkInvalidManyAsync(IReadOnlyCollection<string> tokens, CancellationToken ct = default)
    {
        if (tokens.Count == 0) return 0;
        var list = tokens as string[] ?? tokens.ToArray();
        var now = DateTime.UtcNow;
        return await context.DeviceTokens
            .Where(d => d.IsValid && list.Contains(d.Token))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsValid, false).SetProperty(d => d.UpdatedAt, now), ct);
    }
}
