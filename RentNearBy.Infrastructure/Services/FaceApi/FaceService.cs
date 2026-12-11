using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceApi;

public sealed class FaceService(
    IFaceCheckStore checks, IFaceSessionStore sessions, IFaceFlags flags, IFaceQueueDepth queue, Lazy<IFacePhotoStore> photos,
    IFaceFrameDiscard discard, IRateLimitService limiter, IOptions<FaceOptions> options, ILogger<FaceService> logger, TimeProvider? clock = null, IFaceReadiness? readiness = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private FaceOptions O => options.Value;

    private const int ClaimSeconds = 90;
    private const int InFlightPolls = 4;
    private const int InFlightPollMs = 150;
    private static readonly TimeSpan ReplayTtl = TimeSpan.FromHours(24);

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async Task<BuddyResult<FaceSessionDto>> StartSessionAsync(Guid me, string? deviceId, string clientIp)
    {
        if (await Refused<FaceSessionDto>() is { } refusal) return refusal;
        if (await BusyAsync() is { } busy) return Fail<FaceSessionDto>(busy.Type, busy.Data);

        var facts = await checks.GetFactsAsync(me);
        if (facts is null) return Fail<FaceSessionDto>(SocialErrorTypes.ProfileRequired);
        if (facts.PhotoCount < SocialLimits.PhotosMin) return Fail<FaceSessionDto>(SocialErrorTypes.PhotosRequired);
        if (facts.FaceStatus == FaceStatuses.Verified) return Fail<FaceSessionDto>(SocialErrorTypes.FaceAlreadyVerified);
        if (facts.FaceStatus is FaceStatuses.Checking or FaceStatuses.Review) return Fail<FaceSessionDto>(SocialErrorTypes.FaceAttemptActive);

        var tries = FaceTries.Compute(await checks.TryTimesAsync(me), O.TriesPerDay, Now);
        if (tries.Left == 0) return Fail<FaceSessionDto>(SocialErrorTypes.FaceTriesExhausted, TriesData(tries.NextTryAt));

        var deviceHash = FaceRules.DeviceHash(deviceId, O.DeviceSalt);
        if (deviceHash is null) return await Protocol<FaceSessionDto>(me, SocialErrorTypes.FaceFramesInvalid, "device");
        var lease = new RateLimitPermits(limiter);
        if (await TakeAsync(lease, FaceKeys.Sessions(me, O.SessionsPerHour)) is { } over1) return Fail<FaceSessionDto>(SocialErrorTypes.TooManyRequests, over1);
        if (await TakeAsync(lease, FaceKeys.Ip(clientIp, O.IpPerHour)) is { } over2) return Fail<FaceSessionDto>(SocialErrorTypes.TooManyRequests, over2);

        var record = new FaceSessionRecord(Guid.NewGuid(), me, FaceRules.NewNonce(), FaceRules.ChooseSteps(RandomNumberGenerator.GetInt32), deviceHash, Now);
        bool started;
        try
        {
            started = await sessions.TryStartAsync(record, TimeSpan.FromSeconds(O.SessionTtlSeconds), TimeSpan.FromSeconds(O.NonceTtlSeconds));
        }
        catch (FaceStoreUnavailableException)
        {
            await lease.ReleaseAllAsync();
            return Fail<FaceSessionDto>(SocialErrorTypes.FaceBusy, BusyData());
        }
        if (!started)
        {
            await lease.ReleaseAllAsync();
            return Fail<FaceSessionDto>(SocialErrorTypes.FaceAttemptActive);
        }
        logger.LogInformation("face.session.started");
        return BuddyResult<FaceSessionDto>.Success(new FaceSessionDto
        {
            SessionId = record.SessionId,
            Nonce = record.Nonce,
            Steps = record.Steps,
            ExpiresAt = Now.AddSeconds(O.NonceTtlSeconds),
            TriesLeft = tries.Left,
            IntegrityNonce = FaceRules.IntegrityNonce(record.Nonce, me, record.SessionId),
        });
    }

    public async Task<FacePrecheck> PrecheckAsync(Guid me, Guid sessionId, int attempt)
    {
        // A retry after a lost 202 or a double tap: the same key is the same check, before anything else is looked at.
        if (await checks.FindByKeyAsync(me, FaceRules.KeyOf(sessionId, attempt)) is { } known) return new FacePrecheck(Accepted(known.Id), null);
        if (await Refused<FaceAcceptedDto>() is { } refusal) return new FacePrecheck(refusal, null);
        if (!sessions.IsAvailable) return new FacePrecheck(Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData()), null);

        FaceSessionRecord? session;
        bool alive;
        bool claimHeld = false;
        try
        {
            session = await sessions.GetSessionAsync(sessionId);
            alive = session is not null && await sessions.NonceAliveAsync(sessionId);
            if (session is not null && !alive) claimHeld = await sessions.ClaimHeldAsync(sessionId);
        }
        catch (FaceStoreUnavailableException)
        {
            return new FacePrecheck(Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData()), null);
        }
        if (session is not null && session.UserId == me && !alive && claimHeld)
            return new FacePrecheck(await InFlightAsync(me, FaceRules.KeyOf(sessionId, attempt)), null);
        if (session is null || session.UserId != me || !alive)
            return new FacePrecheck(await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceSessionExpired,
                session is null ? "session_missing" : session.UserId != me ? "session_owner" : "nonce_expired"), null);
        if (await BusyAsync() is { } busy) return new FacePrecheck(Fail<FaceAcceptedDto>(busy.Type, busy.Data), null);
        return new FacePrecheck(null, session);
    }

    public Task<BuddyResult<FaceAcceptedDto>> MalformedBodyAsync(Guid me) => Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "form");

    public async Task<BuddyResult<FaceAcceptedDto>> SubmitAsync(FaceSubmission s, FaceSessionRecord? session = null)
    {
        var me = s.UserId;
        var key = FaceRules.KeyOf(s.SessionId, s.Attempt);
        if (session is null)
        {
            var pre = await PrecheckAsync(me, s.SessionId, s.Attempt);
            if (pre.Answer is not null) return pre.Answer;
            session = pre.Session!;
        }

        var meta = s.Meta;
        if (meta is null) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "meta_unreadable");
        if (!FaceRules.NonceEquals(meta.Nonce, session.Nonce)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceSessionExpired, "nonce");

        if (!FaceRules.FramesShapeOk(s.Frames.Select(f => (long)f.Length).ToList(), O)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid,
            s.Frames.Count < O.FrameMin || s.Frames.Count > O.FrameMax ? "shape_count" : "shape_bytes");
        foreach (var frame in s.Frames)
            if (!FaceRules.FrameOk(frame, O, out var why)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, why);
        if (meta.Lens != FaceRules.FrontLens) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "lens");
        if (!MetaOk(meta)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "meta_limits");
        var loc = meta.Location;
        if (!FaceRules.LocationOk(loc?.Lat, loc?.Lon, loc?.Accuracy, O)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceLocationMissing, "location");
        var deviceHash = FaceRules.DeviceHash(meta.DeviceId, O.DeviceSalt);
        if (deviceHash is null || session.DeviceHash is null || session.DeviceHash != deviceHash)
            return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "device");
        if (!O.LoadTestBypassIntegrity && string.IsNullOrWhiteSpace(meta.IntegrityToken)) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "integrity");

        var facts = await checks.GetFactsAsync(me);
        if (facts is null) return Fail<FaceAcceptedDto>(SocialErrorTypes.ProfileRequired);
        if (facts.PhotoCount < SocialLimits.PhotosMin) return Fail<FaceAcceptedDto>(SocialErrorTypes.PhotosRequired);
        if (facts.FaceStatus == FaceStatuses.Verified) return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceAlreadyVerified);
        if (facts.FaceStatus is FaceStatuses.Checking or FaceStatuses.Review) return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceAttemptActive);
        var tries = FaceTries.Compute(await checks.TryTimesAsync(me), O.TriesPerDay, Now);
        if (tries.Left == 0) return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceTriesExhausted, TriesData(tries.NextTryAt));

        bool claimed;
        try
        {
            claimed = await sessions.TryClaimAsync(s.SessionId, TimeSpan.FromSeconds(ClaimSeconds));
        }
        catch (FaceStoreUnavailableException)
        {
            return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData());
        }
        if (!claimed) return await InFlightAsync(me, key);

        BuddyResult<FaceAcceptedDto> result;
        try
        {
            result = await StoreAndQueueAsync(s, session, meta, deviceHash, facts, tries.Left, key);
        }
        catch
        {
            await BestEffort(() => sessions.ReleaseClaimAsync(s.SessionId));
            throw;
        }
        await BestEffort(() => sessions.ReleaseClaimAsync(s.SessionId));
        return result;
    }

    private async Task<BuddyResult<FaceAcceptedDto>> InFlightAsync(Guid me, string key)
    {
        for (var i = 0; i < InFlightPolls; i++)
        {
            await Task.Delay(InFlightPollMs);
            if (await checks.FindByKeyAsync(me, key) is { } twin) return Accepted(twin.Id);
        }
        return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData());
    }

    private async Task<BuddyResult<FaceAcceptedDto>> StoreAndQueueAsync(
        FaceSubmission s, FaceSessionRecord session, FaceMetaRequest meta, string deviceHash, FaceUserFacts facts, int triesLeft, string key)
    {
        var me = s.UserId;
        var loc = meta.Location;
        var lease = new RateLimitPermits(limiter);
        var device = FaceKeys.Device(deviceHash, O.DevicePer24Hours);
        var taken = await lease.TakeAsync(device.Key, device.Max, device.Window);
        if (!taken.IsAllowed) return Fail<FaceAcceptedDto>(SocialErrorTypes.TooManyRequests, LimitData(taken, device.Window));

        var checkId = Guid.NewGuid();
        var paths = new List<string>(s.Frames.Count);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, O.FrameStoreSeconds)));
        try
        {
            foreach (var frame in s.Frames)
            {
                using var stream = new MemoryStream(frame, writable: false);
                paths.Add(await photos.Value.SaveFrameAsync(me, checkId, stream, deadline.Token).WaitAsync(deadline.Token));
            }
        }
        catch (Exception ex)
        {
            await discard.DiscardAsync(paths);
            await lease.ReleaseAllAsync();
            if (ex is InvalidPhotoException) return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "decode");
            logger.LogWarning("face.frames.store_failed {Kind}", ex.GetType().Name);
            return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData());
        }

        var consumed = false;
        try
        {
            if (!await sessions.ConsumeNonceAsync(s.SessionId))
            {
                logger.LogWarning("face.frames.nonce_gone");
                await discard.DiscardAsync(paths);
                await lease.ReleaseAllAsync();
                return await checks.FindByKeyAsync(me, key) is { } raced ? Accepted(raced.Id) : Fail<FaceAcceptedDto>(SocialErrorTypes.FaceSessionExpired);
            }
            consumed = true;
            // BE-34: the same frame bundle is never accepted twice (24 h). Set only by the one request that consumed the nonce.
            var frameHash = FaceRules.FrameBundleHash(s.Frames);
            if (!await sessions.TrySetReplayAsync(frameHash, ReplayTtl))
            {
                await Cleanup(me, s.SessionId, checkId, paths, lease);
                return await Protocol<FaceAcceptedDto>(me, SocialErrorTypes.FaceFramesInvalid, "replay");
            }
            await sessions.SetPayloadAsync(checkId, Payload(session, meta, frameHash, device.Key, taken.Token), TimeSpan.FromSeconds(O.PayloadTtlSeconds));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is not FaceStoreUnavailableException) logger.LogError("face.store.failed {Kind}", ex.GetType().Name);
            await discard.DiscardAsync(paths);
            await lease.ReleaseAllAsync();
            if (consumed)
            {
                await BestEffort(() => sessions.DeletePayloadAsync(checkId));
                await BestEffort(() => sessions.ReleaseActiveAsync(me, s.SessionId));
            }
            return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData());
        }

        bool inserted;
        try
        {
            inserted = await checks.InsertQueuedAsync(new FaceQueuedInsert(
                checkId, me, key, string.Join(',', session.Steps), facts.PhotoCount, s.Frames.Count, paths.ToArray(), Now.AddDays(7),
                deviceHash, FaceRules.Round(loc!.Lat!.Value), FaceRules.Round(loc.Lon!.Value), (short)Math.Min(loc.Accuracy!.Value, short.MaxValue),
                loc.Mock == true, string.Empty));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("face.insert.failed {Kind}", ex.GetType().Name);
            FaceCheckRow? landed = null;
            try
            {
                landed = await checks.FindByKeyAsync(me, key);
            }
            catch (Exception lookup) when (lookup is not OperationCanceledException)
            {
                logger.LogWarning("face.insert.lookup_failed {Kind}", lookup.GetType().Name);
            }
            if (landed is { } row && row.Id == checkId) inserted = true;
            else
            {
                await Cleanup(me, s.SessionId, checkId, paths, lease);
                return Fail<FaceAcceptedDto>(SocialErrorTypes.FaceBusy, BusyData());
            }
        }
        if (!inserted)
        {
            await Cleanup(me, s.SessionId, checkId, paths, lease);
            if (await checks.FindByKeyAsync(me, key) is { } twin) return Accepted(twin.Id);
            var now = await checks.GetFactsAsync(me);
            return Fail<FaceAcceptedDto>(now?.FaceStatus == FaceStatuses.Verified ? SocialErrorTypes.FaceAlreadyVerified : SocialErrorTypes.FaceAttemptActive);
        }

        logger.LogInformation("face.frames.accepted");
        await BestEffort(async () =>
        {
            await sessions.SetResultAsync(checkId, new FaceResult(me, FaceUserStates.Checking, triesLeft - 1, null), TimeSpan.FromSeconds(O.ResultTtlSeconds));
            await sessions.ReleaseActiveAsync(me, s.SessionId);
        });
        return Accepted(checkId);
    }

    public async Task<BuddyResult<FaceStatusDto>> StatusAsync(Guid me)
    {
        if (await Refused<FaceStatusDto>() is { } refusal) return refusal;
        var facts = await checks.GetFactsAsync(me);
        if (facts is null) return Fail<FaceStatusDto>(SocialErrorTypes.ProfileRequired);
        var tries = FaceTries.Compute(await checks.TryTimesAsync(me), O.TriesPerDay, Now);
        var last = await checks.LastAsync(me);
        return BuddyResult<FaceStatusDto>.Success(new FaceStatusDto
        {
            Status = facts.FaceStatus,
            VerifiedAt = facts.FaceStatus == FaceStatuses.Verified ? facts.FaceVerifiedAt : null,
            TriesLeft = tries.Left,
            NextTryAt = tries.NextTryAt,
            PhotoCount = facts.PhotoCount,
            LastResult = last is null ? null : new FaceLastResultDto { State = FaceUserStates.Of(last.State), Hint = FaceHints.Of(last.State, last.Reason) },
        });
    }

    public async Task<FaceCheckStatusDto?> CheckAsync(Guid me, Guid checkId)
    {
        var cached = await sessions.GetResultAsync(checkId);
        if (cached is not null)
            return cached.UserId == me ? new FaceCheckStatusDto { State = cached.State, TriesLeft = cached.TriesLeft, NextTryAt = cached.NextTryAt, Hint = cached.Hint } : null;
        var row = await checks.GetAsync(me, checkId);
        if (row is null) return null;
        var tries = FaceTries.Compute(await checks.TryTimesAsync(me), O.TriesPerDay, Now);
        return new FaceCheckStatusDto { State = FaceUserStates.Of(row.State), TriesLeft = tries.Left, NextTryAt = tries.NextTryAt, Hint = FaceHints.Of(row.State, row.Reason) };
    }

    private async Task<BuddyResult<T>?> Refused<T>()
        => O.Enabled && readiness?.Missing() is null && await flags.VerifyEnabledAsync() ? null : Fail<T>(SocialErrorTypes.FaceDisabled, BusyData());

    private async Task<(string Type, object Data)?> BusyAsync()
        => await queue.DepthAsync(O.QueueMax) >= O.QueueMax ? (SocialErrorTypes.FaceBusy, BusyData()) : null;

    private object BusyData() => new { retryAfterSeconds = O.BusyRetryAfterSeconds };

    private object TriesData(DateTime? next)
        => new { nextTryAt = next, retryAfterSeconds = next is { } at ? RateLimitRetry.Seconds(at, Now) : O.TriesRetryAfterSeconds };

    private async Task<object?> TakeAsync(RateLimitPermits lease, BuddyRateLimit limit)
    {
        var taken = await lease.TakeAsync(limit.Key, limit.Max, limit.Window);
        return taken.IsAllowed ? null : LimitData(taken, limit.Window);
    }

    private static object LimitData(RateLimitResult taken, TimeSpan window) => RateLimitRetry.Data(taken.RetryAfter, window) ?? new { retryAfterSeconds = 60 };

    private async Task<BuddyResult<T>> Protocol<T>(Guid me, string type, string reason)
    {
        logger.LogWarning("face.protocol.refused {Reason}", reason);
        var bad = FaceKeys.Bad(me, O.BadRequestsPerHour);
        var taken = await limiter.CheckAsync(bad.Key, bad.Max, bad.Window);
        return taken.IsAllowed ? Fail<T>(type) : Fail<T>(SocialErrorTypes.TooManyRequests, RateLimitRetry.Data(taken.RetryAfter, bad.Window));
    }

    private bool MetaOk(FaceMetaRequest m)
        => (m.IntegrityToken?.Length ?? 0) <= 8192 && (m.Orientation?.Length ?? 0) <= 20 && (m.StepTimingsMs?.Length ?? 0) <= 16
           && (m.Landmarks is not { } lm || (lm.GetRawText().Length <= FaceRules.MaxLandmarkJsonBytes));

    private static string Payload(FaceSessionRecord session, FaceMetaRequest m, string frameHash, string deviceKey, string? deviceToken) => JsonSerializer.Serialize(new
    {
        sessionId = session.SessionId, userId = session.UserId, nonce = session.Nonce, steps = session.Steps, frameHash,
        integrityToken = m.IntegrityToken, stepTimingsMs = m.StepTimingsMs, orientation = m.Orientation,
        landmarks = m.Landmarks, mock = m.Location?.Mock == true, deviceKey, deviceToken,
    });

    private async Task Cleanup(Guid me, Guid sessionId, Guid checkId, List<string> paths, RateLimitPermits lease)
    {
        await discard.DiscardAsync(paths);
        await BestEffort(() => sessions.DeletePayloadAsync(checkId));
        await BestEffort(() => sessions.ReleaseActiveAsync(me, sessionId));
        await lease.ReleaseAllAsync();
    }

    private async Task BestEffort(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.besteffort.failed {Kind}", ex.GetType().Name);
        }
    }

    private static BuddyResult<FaceAcceptedDto> Accepted(Guid id) => BuddyResult<FaceAcceptedDto>.Success(new FaceAcceptedDto { CheckId = id });

    private static BuddyResult<T> Fail<T>(string type, object? data = null) => BuddyResult<T>.Fail(type, data);
}

public sealed record FacePrecheck(BuddyResult<FaceAcceptedDto>? Answer, FaceSessionRecord? Session);

public sealed record FaceSubmission(Guid UserId, Guid SessionId, int Attempt, IReadOnlyList<byte[]> Frames, FaceMetaRequest? Meta);
