using RentNearBy.Core.Models.Face;

namespace RentNearBy.Core.Interfaces.Face;

public interface IFaceSessionStore
{
    bool IsAvailable { get; }

    // Atomic: takes the user's active lock and stores the session record and the nonce. An earlier attempt that is not uploading is replaced
    // (its nonce dies). False = an upload of the earlier attempt is in flight.
    Task<bool> TryStartAsync(FaceSessionRecord session, TimeSpan sessionTtl, TimeSpan nonceTtl);

    Task<FaceSessionRecord?> GetSessionAsync(Guid sessionId);

    Task<bool> NonceAliveAsync(Guid sessionId);

    // Atomic single use: true for exactly one caller.
    Task<bool> ConsumeNonceAsync(Guid sessionId);

    Task<bool> TryClaimAsync(Guid sessionId, TimeSpan ttl);

    Task<bool> ClaimHeldAsync(Guid sessionId);

    Task ReleaseClaimAsync(Guid sessionId);

    Task<bool> TrySetReplayAsync(string frameHash, TimeSpan ttl);

    Task ReleaseActiveAsync(Guid userId, Guid sessionId);

    Task SetPayloadAsync(Guid checkId, string json, TimeSpan ttl);

    Task<string?> GetPayloadAsync(Guid checkId);

    Task DeletePayloadAsync(Guid checkId);

    Task SetResultAsync(Guid checkId, FaceResult result, TimeSpan ttl);

    Task<FaceResult?> GetResultAsync(Guid checkId);
}

public sealed class FaceStoreUnavailableException(Exception? inner = null) : InvalidOperationException("The face session store is not available.", inner);

public interface IFaceFlags
{
    Task<bool> VerifyEnabledAsync();

    Task<bool> GateEnabledAsync();

    void Invalidate();
}

public interface IFaceReadiness
{
    // Null = a check can run; else the short name of what is missing.
    string? Missing();
}

public interface IFaceQueueDepth
{
    Task<int> DepthAsync(int cap);
}

public interface IFaceCheckStore
{
    Task<FaceUserFacts?> GetFactsAsync(Guid userId);

    Task<IReadOnlyList<DateTime>> TryTimesAsync(Guid userId);

    Task<FaceCheckRow?> FindByKeyAsync(Guid userId, string key);

    Task<FaceCheckRow?> GetAsync(Guid userId, Guid checkId);

    Task<FaceCheckRow?> LastAsync(Guid userId);

    Task<bool> InsertQueuedAsync(FaceQueuedInsert insert);

    Task<int> QueuedCountAsync(int cap);
}

public sealed record FaceUserFacts(string FaceStatus, DateTime? FaceVerifiedAt, int PhotoCount);

public sealed record FaceCheckRow(Guid Id, string State, DateTime CreatedAt, string? Reason = null);

public sealed record FaceQueuedInsert(
    Guid Id, Guid UserId, string Key, string Challenge, int PhotoCount, int FrameCount, string[] FramePaths, DateTime FramesExpireAt,
    string? DeviceHash, float Latitude, float Longitude, short AccuracyM, bool Mock, string ModelVersion);

public interface IFaceFrameDiscard
{
    Task DiscardAsync(IReadOnlyCollection<string> paths);
}
