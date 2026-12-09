using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed class FaceStageListener(IServiceScopeFactory scopes, IFaceEmbeddingIndex index, ILogger<FaceStageListener> logger) : IFaceSettledListener
{
    public const string EmbeddingSql = $"""SELECT "Embedding", "ModelVersion" FROM "FaceChecks" WHERE "Id" = @id AND "State" = '{FaceCheckStates.AwaitingAdmin}' AND "Embedding" IS NOT NULL""";

    public static InboxPushSpec? NoticeFor(string checkState, Guid userId, Guid checkId) => checkState switch
    {
        FaceCheckStates.AwaitingAdmin => FaceNoticeCopy.UnderReview(userId, checkId),
        FaceCheckStates.AutoRejected => FaceNoticeCopy.NotPassed(userId, checkId),
        _ => null,
    };

    public async Task OnSettledAsync(Guid userId, Guid checkId, string checkState, CancellationToken ct)
    {
        if (NoticeFor(checkState, userId, checkId) is { } notice)
        {
            using var scope = scopes.CreateScope();
            await InboxPush.WriteOnceAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), [notice], ct);
        }
        if (checkState != FaceCheckStates.AwaitingAdmin) return;
        await Safe(() => AddToIndexAsync(userId, checkId, ct));
    }

    private async Task AddToIndexAsync(Guid userId, Guid checkId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = (await db.Database.SqlQueryRaw<EmbeddingRow>(EmbeddingSql, new Npgsql.NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = checkId }).ToListAsync(ct)).FirstOrDefault();
        if (FaceEmbeddings.FromBytes(row?.Embedding) is { } vector) index.Add(userId, row!.ModelVersion, vector);
    }

    private async Task Safe(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.listener.failed {Kind}", ex.GetType().Name);
        }
    }

    public sealed class EmbeddingRow
    {
        public byte[]? Embedding { get; set; }
        public string ModelVersion { get; set; } = string.Empty;
    }
}
