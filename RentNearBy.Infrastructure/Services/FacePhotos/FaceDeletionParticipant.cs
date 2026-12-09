using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

public sealed class FaceDeletionParticipant(
    ApplicationDbContext db, FaceDeletionQueue queue, IServiceProvider services, IConfiguration configuration, ILogger<FaceDeletionParticipant> logger)
    : IAccountDeletionParticipant
{
    public int Order => 30;

    private IReadOnlyList<DeletionRow> _queued = [];

    public Task<IReadOnlyList<AccountDeletionBlock>> CheckAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccountDeletionBlock>>([]);

    public async Task OnDeletingAsync(Guid userId, CancellationToken ct = default)
        => _queued = await FaceDeletionQueue.EnqueueUserAssetsAsync(db, userId, ct);

    public async Task AfterCommitAsync(Guid userId, CancellationToken ct = default)
    {
        await queue.RunNowAsync(_queued, ct);
        if (!FaceStoreConfig.IsConfigured(configuration)) return;
        try
        {
            await services.GetRequiredService<IFacePhotoStore>().DeleteAllForUserAsync(userId, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Face picture cleanup failed for deleted user {UserId}", userId);
        }
    }
}
