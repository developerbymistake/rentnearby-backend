using System.Text.Json;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed record FaceStageJob(
    Guid CheckId, Guid UserId, IReadOnlyList<string> Steps, IReadOnlyList<string> FramePaths, bool HasLocation,
    string? IntegrityToken, string ExpectedNonce, IReadOnlyList<int>? StepTimingsMs, JsonElement? Landmarks)
{
    // Null = the payload is gone, unreadable or another user's: no answer can be had (an Error row), never a verdict.
    public static FaceStageJob? From(FaceWorkItem item, string? payloadJson)
    {
        if (string.IsNullOrEmpty(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var p = doc.RootElement;
            var userId = p.GetProperty("userId").GetGuid();
            var sessionId = p.GetProperty("sessionId").GetGuid();
            var nonce = p.GetProperty("nonce").GetString();
            var frameHash = p.GetProperty("frameHash").GetString();
            if (userId != item.UserId || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(frameHash)) return null;
            var steps = p.GetProperty("steps").EnumerateArray().Select(s => s.GetString() ?? string.Empty).ToArray();
            var token = p.TryGetProperty("integrityToken", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            int[]? timings = p.TryGetProperty("stepTimingsMs", out var st) && st.ValueKind == JsonValueKind.Array ? st.EnumerateArray().Select(x => x.GetInt32()).ToArray() : null;
            JsonElement? landmarks = p.TryGetProperty("landmarks", out var lm) && lm.ValueKind == JsonValueKind.Array ? lm.Clone() : null;
            return new FaceStageJob(item.CheckId, item.UserId, steps, item.FramePaths, item.Latitude is not null && item.Longitude is not null, token,
                FaceRules.IntegrityRequestHash(FaceRules.IntegrityNonce(nonce, userId, sessionId), frameHash), timings, landmarks);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return null;
        }
    }
}

// A transient failure (Google, Cloudinary, a profile-photo fetch): the worker retries the run once, then ends it as Error. Never a verdict.
public sealed class FaceStageUnavailableException(string stage) : InvalidOperationException($"Stage {stage} had no answer.")
{
    public string Stage { get; } = stage;
}

public sealed class FaceStageRunner(
    IFaceModelSet models, IFaceImageDecoder decoder, IFaceIntegrityVerifier integrity, IFacePhotoStore frames, IFaceProfilePhotos photos,
    IFaceEmbeddingIndex index, FaceStageOptions options, ILogger<FaceStageRunner> logger) : IFaceStageRunner
{
    public async Task<FaceStageOutcome> RunAsync(FaceWorkItem item, IFaceStageClock clock, CancellationToken ct)
    {
        var version = models.ModelVersion;
        FaceStageOutcome Reject(string reason) => new FaceStageOutcome.Rejected(FaceCheckStates.AutoRejected, reason, version);
        FaceStageOutcome Gone(string reason) => new FaceStageOutcome.Rejected(FaceCheckStates.Error, reason, version);

        var job = FaceStageJob.From(item, item.PayloadJson);
        if (job is null) return Gone(FaceReasonCodes.PayloadGone);
        if (Cheap(job) is { } cheap) return Reject(cheap);

        IntegrityVerdict verdict;
        using (clock.Stage("integrity")) verdict = await VerifyAsync(job, ct);
        if (verdict.Outcome != IntegrityOutcome.Trusted)
            logger.LogWarning("face.integrity.verdict {Outcome} {Why} {CheckId}", verdict.Outcome, verdict.Summary, job.CheckId);
        if (verdict.Outcome == IntegrityOutcome.Unavailable) throw new FaceStageUnavailableException("integrity");
        if (verdict.Outcome == IntegrityOutcome.Untrusted) return Reject(FaceReasonCodes.DeviceUntrusted);

        byte[]?[] raw;
        using (clock.Stage("read")) raw = await Task.WhenAll(job.FramePaths.Select(p => frames.ReadAsync(job.UserId, p, ct)));
        if (raw.Any(r => r is null)) return Gone(FaceReasonCodes.FramesGone);

        FaceImage[] images;
        FrameReading[] readings;
        try
        {
            using (clock.Stage("decode")) images = raw.Select(r => decoder.Decode(r!, options.DecodeMaxEdgePx)).ToArray();
        }
        catch (FaceImageInvalidException)
        {
            return Reject(FaceReasonCodes.FramesInvalid);
        }
        using (clock.Stage("detect")) readings = images.Select(i => FacePixelStats.Read(i, models.Detector.Detect(i))).ToArray();

        var quality = FaceFrameQuality.Evaluate(readings, options);
        if (quality.Reason is not null) return Reject(quality.Reason);
        if (FaceChallenge.Evaluate(job.Steps, readings, quality, options) is { } challenge)
        {
            // Numbers only, for tuning the phone's turn angle against MinYawSpan.
            logger.LogInformation("face.challenge.failed {YawSpan} {Frames}", FaceChallenge.YawSpan(quality.Good.Select(i => quality.Faces[i]!)), quality.Good.Count);
            return Reject(challenge);
        }
        var phone = FacePhoneLandmarks.Parse(job.Landmarks);
        var mismatch = FacePhoneLandmarks.Consistent(phone, quality.Faces, options) == false;
        if (mismatch) return Reject(FaceReasonCodes.ChallengeFailed);

        float spoof;
        using (clock.Stage("spoof"))
            spoof = quality.Good.OrderByDescending(i => readings[i].Sharpness).Take(options.SpoofFramesMax).Average(i => models.Spoof.Score(images[i], quality.Faces[i]!).Live);
        if (FaceSpoofRule.Rejects(spoof, quality.Good.Max(i => readings[i].ScreenSignal), options)) return Reject(FaceReasonCodes.SpoofSuspected);

        IReadOnlyList<FaceProfilePhoto> profile;
        using (clock.Stage("photos")) profile = await photos.LoadAsync(job.UserId, options.ProfilePhotosMax, ct);
        if (profile.Count < SocialLimits.PhotosMin) return Gone(FaceReasonCodes.PhotosGone);

        // No matching photo at all rejects; when only some miss, the admin sees which ones.
        Matched matched;
        using (clock.Stage("embed")) matched = Match(images, readings, quality, profile);
        // Numbers only: how close the worst frame (often a turned head) comes to the threshold.
        logger.LogInformation("face.frames.consistency {Lowest} {Frames}", matched.LowestFrameScore, quality.Good.Count);
        if (matched.NoFace.Count + matched.NoMatch.Count >= profile.Count) return Reject(FaceReasonCodes.NoMatch);
        if (matched.LowestFrameScore < models.MatchThreshold) return Reject(FaceReasonCodes.ChallengeFailed);

        DuplicateScan scan;
        using (clock.Stage("duplicate")) scan = await index.FindAsync(matched.Embedding, [models.EmbeddingModel, version], job.UserId, models.DuplicateThreshold, ct);
        if (!scan.Complete) logger.LogWarning("face.duplicate.incomplete {CheckId}", job.CheckId);

        var embedding = FaceEmbeddings.ToBytes(matched.Embedding);
        return new FaceStageOutcome.Passed(new FacePassData(
            matched.Score, spoof, true, verdict.Summary.Length > FaceCheckLimits.IntegritySummaryMax ? verdict.Summary[..FaceCheckLimits.IntegritySummaryMax] : verdict.Summary, scan.OtherUserId is not null, scan.OtherUserId,
            embedding, KeepPaths(job.FramePaths, readings, quality.Good, matched.FrameIndex, options.KeepFramesMax), version,
            profile.Select(p => p.Id).ToList(), matched.NoFace, matched.NoMatch, FacePhoneLandmarks.MedianProtrusion(phone), mismatch));
    }

    public string? Cheap(FaceStageJob job)
    {
        if (job.FramePaths.Count < options.MinGoodFrames) return FaceReasonCodes.FramesInvalid;
        if (!job.HasLocation) return FaceReasonCodes.LocationMissing;
        if (!FaceChallenge.TimingsPlausible(job.Steps, job.StepTimingsMs, options)) return FaceReasonCodes.ChallengeFailed;
        return null;
    }

    private async Task<IntegrityVerdict> VerifyAsync(FaceStageJob job, CancellationToken ct)
    {
        try
        {
            return await integrity.VerifyAsync(job.IntegrityToken, job.ExpectedNonce, ct).WaitAsync(TimeSpan.FromSeconds(options.IntegrityCallSeconds), ct);
        }
        catch (TimeoutException)
        {
            return new IntegrityVerdict(IntegrityOutcome.Unavailable, "timeout");
        }
    }

    private sealed record Matched(float Score, float[] Embedding, int FrameIndex, IReadOnlyList<Guid> NoFace, IReadOnlyList<Guid> NoMatch, float LowestFrameScore);

    // The selfie is the frame that matches best; with no match at all it is the most frontal sharp one.
    private Matched Match(IReadOnlyList<FaceImage> images, IReadOnlyList<FrameReading> readings, FrameQuality quality, IReadOnlyList<FaceProfilePhoto> profile)
    {
        var frames = quality.Good.OrderBy(i => Math.Abs(FaceGeometry.YawProxy(quality.Faces[i]!))).ThenByDescending(i => readings[i].Sharpness)
            .Take(options.MatchFramesMax).Select(i => (Index: i, Vector: models.Embedder.Embed(images[i], quality.Faces[i]!))).ToList();

        var noFace = new List<Guid>();
        var noMatch = new List<Guid>();
        float? best = null;
        var selfie = frames[0];
        foreach (var photo in profile)
        {
            var vectors = FacePhotoMatch.Vectors(models, decoder, photo.Bytes, options);
            if (vectors.Count == 0)
            {
                noFace.Add(photo.Id);
                continue;
            }
            var photoBest = -1f;
            foreach (var frame in frames)
            {
                var score = FacePhotoMatch.Best(frame.Vector, vectors);
                photoBest = Math.Max(photoBest, score);
                if (best is null || score > best) (best, selfie) = (score, frame);
            }
            if (photoBest < models.MatchThreshold) noMatch.Add(photo.Id);
        }

        // Every good frame, the turned ones too, must be the selfie's person.
        var embedded = frames.ToDictionary(f => f.Index, f => f.Vector);
        var lowest = 1f;
        foreach (var i in quality.Good.Where(i => i != selfie.Index))
        {
            var vector = embedded.TryGetValue(i, out var known) ? known : models.Embedder.Embed(images[i], quality.Faces[i]!);
            lowest = Math.Min(lowest, FaceEmbeddings.Cosine(selfie.Vector, vector));
        }
        return new Matched(best ?? 0f, selfie.Vector, selfie.Index, noFace, noMatch, lowest);
    }

    public static IReadOnlyList<string> KeepPaths(IReadOnlyList<string> paths, IReadOnlyList<FrameReading> readings, IReadOnlyList<int> good, int matchedIndex, int max)
        => good.Where(i => i != matchedIndex).OrderByDescending(i => readings[i].Sharpness).Prepend(matchedIndex).Take(max).Select(i => paths[i]).ToList();
}
