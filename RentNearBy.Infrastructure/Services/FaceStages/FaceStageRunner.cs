using System.Text.Json;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;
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
        if (FaceChallenge.Evaluate(job.Steps, readings, quality, options) is { } challenge) return Reject(challenge);
        var phone = FacePhoneLandmarks.Parse(job.Landmarks);
        if (FacePhoneLandmarks.Consistent(phone, quality.Faces, options) == false) return Reject(FaceReasonCodes.ChallengeFailed);
        var flatness = FacePhoneLandmarks.Flatness(phone, options);

        float spoof;
        using (clock.Stage("spoof"))
            spoof = quality.Good.OrderByDescending(i => readings[i].Sharpness).Take(options.SpoofFramesMax).Average(i => models.Spoof.Score(images[i], quality.Faces[i]!).Live);
        if (FaceSpoofRule.Rejects(spoof, quality.Good.Max(i => readings[i].ScreenSignal), flatness, options)) return Reject(FaceReasonCodes.SpoofSuspected);

        IReadOnlyList<byte[]> profile;
        using (clock.Stage("photos")) profile = await photos.LoadAsync(job.UserId, options.ProfilePhotosMax, ct);
        if (profile.Count < 2) return Gone(FaceReasonCodes.PhotosGone);

        Matched? matched;
        try
        {
            using (clock.Stage("embed")) matched = Match(images, readings, quality, profile);
        }
        catch (FaceImageInvalidException)
        {
            return Gone(FaceReasonCodes.PhotosGone);
        }
        if (matched is null || matched.Score < options.RejectBelowMatch) return Reject(FaceReasonCodes.NoMatch);

        DuplicateScan scan;
        using (clock.Stage("duplicate")) scan = await index.FindAsync(matched.Embedding, [models.EmbeddingModel, version], job.UserId, options.DuplicateAbove, ct);
        if (!scan.Complete) logger.LogWarning("face.duplicate.incomplete {CheckId}", job.CheckId);

        var embedding = FaceEmbeddings.ToBytes(matched.Embedding);
        return new FaceStageOutcome.Passed(new FacePassData(
            matched.Score, spoof, true, verdict.Summary.Length > FaceCheckLimits.IntegritySummaryMax ? verdict.Summary[..FaceCheckLimits.IntegritySummaryMax] : verdict.Summary, scan.OtherUserId is not null, scan.OtherUserId,
            embedding, KeepPaths(job.FramePaths, readings, quality.Good, matched.FrameIndex, options.KeepFramesMax), version));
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

    private sealed record Matched(float Score, float[] Embedding, int FrameIndex);

    private Matched? Match(IReadOnlyList<FaceImage> images, IReadOnlyList<FrameReading> readings, FrameQuality quality, IReadOnlyList<byte[]> profile)
    {
        var photoVectors = new List<float[]>();
        foreach (var jpeg in profile.Take(options.ProfilePhotosMax))
        {
            var image = decoder.Decode(jpeg, options.DecodeMaxEdgePx);
            var face = models.Detector.Detect(image).Where(f => f.Score >= options.MinFaceScore).OrderByDescending(f => f.Width * f.Height).FirstOrDefault();
            if (face is not null) photoVectors.Add(models.Embedder.Embed(image, face));
        }
        if (photoVectors.Count == 0) return null;

        var candidates = quality.Good.OrderBy(i => Math.Abs(FaceGeometry.YawProxy(quality.Faces[i]!))).ThenByDescending(i => readings[i].Sharpness).Take(options.MatchFramesMax);
        Matched? best = null;
        foreach (var i in candidates)
        {
            var vector = models.Embedder.Embed(images[i], quality.Faces[i]!);
            var score = photoVectors.Max(p => FaceEmbeddings.Cosine(vector, p));
            if (best is null || score > best.Score) best = new Matched(score, vector, i);
        }
        return best;
    }

    public static IReadOnlyList<string> KeepPaths(IReadOnlyList<string> paths, IReadOnlyList<FrameReading> readings, IReadOnlyList<int> good, int matchedIndex, int max)
        => good.Where(i => i != matchedIndex).OrderByDescending(i => readings[i].Sharpness).Prepend(matchedIndex).Take(max).Select(i => paths[i]).ToList();
}
