using System.Numerics;
using System.Text.Json;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Core.Models.Face;

public sealed record FrameReading(int Width, int Height, float Sharpness, float Brightness, float ScreenSignal, ulong DHash, IReadOnlyList<DetectedFace> Faces);

public static class FaceGeometry
{
    public static float YawProxy(DetectedFace f)
    {
        if (f.Landmarks.Count < 3) return 0f;
        var eyeDistance = Math.Abs(f.Landmarks[1].X - f.Landmarks[0].X);
        if (eyeDistance < 1e-3f) return 0f;
        return (f.Landmarks[2].X - (f.Landmarks[0].X + f.Landmarks[1].X) / 2f) / eyeDistance;
    }
}

public enum StageKind { Ok, Reject, Error }

public readonly record struct StageVerdict(StageKind Kind, string? Reason)
{
    public static readonly StageVerdict Ok = new(StageKind.Ok, null);

    public static StageVerdict Reject(string reason) => new(StageKind.Reject, reason);

    public static StageVerdict Fail(string reason) => new(StageKind.Error, reason);

    public bool IsOk => Kind == StageKind.Ok;
}

public static class FaceFrameQuality
{
    private static readonly string[] Priority = [FaceReasonCodes.NoFace, FaceReasonCodes.SmallFace, FaceReasonCodes.Blurry, FaceReasonCodes.Dark];

    public static string? JudgeFrame(FrameReading f, FaceStageOptions o, out DetectedFace? face)
    {
        face = null;
        var faces = f.Faces.Where(x => x.Score >= o.MinFaceScore).ToList();
        if (faces.Count == 0) return FaceReasonCodes.NoFace;
        if (faces.Count > 1) return FaceReasonCodes.MultiFace;
        face = faces[0];
        var frameEdge = Math.Min(f.Width, f.Height);
        if (frameEdge <= 0 || Math.Min(face.Width, face.Height) / frameEdge < o.MinFaceEdgeRatio) return FaceReasonCodes.SmallFace;
        if (f.Sharpness < o.MinSharpness) return FaceReasonCodes.Blurry;
        if (f.Brightness < o.MinBrightness || f.Brightness > o.MaxBrightness) return FaceReasonCodes.Dark;
        return null;
    }

    // A second person in ANY frame rejects. Otherwise at least MinGoodFrames frames must pass; the reason is the most common failure.
    public static FrameQuality Evaluate(IReadOnlyList<FrameReading> frames, FaceStageOptions o)
    {
        var reasons = new string?[frames.Count];
        var faces = new DetectedFace?[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            reasons[i] = JudgeFrame(frames[i], o, out var face);
            faces[i] = reasons[i] is null ? face : null;
        }
        var good = Enumerable.Range(0, frames.Count).Where(i => reasons[i] is null).ToList();
        if (reasons.Contains(FaceReasonCodes.MultiFace)) return new FrameQuality(FaceReasonCodes.MultiFace, good, faces);
        if (good.Count >= o.MinGoodFrames) return new FrameQuality(null, good, faces);
        var dominant = reasons.Where(r => r is not null).GroupBy(r => r!)
            .OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(Priority, g.Key)).Select(g => g.Key).FirstOrDefault();
        return new FrameQuality(dominant ?? FaceReasonCodes.NoFace, good, faces);
    }
}

public sealed record FrameQuality(string? Reason, IReadOnlyList<int> Good, IReadOnlyList<DetectedFace?> Faces);

public sealed record PhoneLandmark(float[] Nose, float[] Left, float[] Right)
{
    public float EarDistance => Math.Abs(Right[0] - Left[0]);

    public float YawProxy => EarDistance < 1e-4f ? 0f : (Nose[0] - (Left[0] + Right[0]) / 2f) / EarDistance;

    public float Protrusion => EarDistance < 1e-4f ? 0f : ((Left[2] + Right[2]) / 2f - Nose[2]) / EarDistance;
}

public static class FaceChallenge
{
    public const string TurnPrefix = "turn_";

    public static bool NeedsTurn(IReadOnlyList<string> steps) => steps.Any(s => s.StartsWith(TurnPrefix, StringComparison.Ordinal));

    public static bool TimingsPlausible(IReadOnlyList<string> steps, IReadOnlyList<int>? timingsMs, FaceStageOptions o)
        => timingsMs is not null && steps.Count > 0 && timingsMs.Count == steps.Count && timingsMs.All(t => t >= o.StepMinMs && t <= o.StepMaxMs);

    public static float YawSpan(IEnumerable<DetectedFace> faces)
    {
        var yaws = faces.Select(f => FaceGeometry.YawProxy(f)).ToList();
        return yaws.Count < 2 ? 0f : yaws.Max() - yaws.Min();
    }

    public static bool StillBundle(IReadOnlyList<FrameReading> frames, FaceStageOptions o)
    {
        if (frames.Count < 2) return false;
        for (var i = 1; i < frames.Count; i++)
            if (BitOperations.PopCount(frames[i].DHash ^ frames[i - 1].DHash) > o.StillFrameMaxHamming) return false;
        return true;
    }

    public static string? Evaluate(IReadOnlyList<string> steps, IReadOnlyList<FrameReading> frames, FrameQuality quality, FaceStageOptions o)
    {
        if (StillBundle(frames, o)) return FaceReasonCodes.ChallengeFailed;
        if (NeedsTurn(steps))
        {
            var faces = quality.Good.Select(i => quality.Faces[i]!).ToList();
            if (YawSpan(faces) < o.MinYawSpan) return FaceReasonCodes.ChallengeFailed;
        }
        return null;
    }
}

public static class FacePhoneLandmarks
{
    public static IReadOnlyList<PhoneLandmark>? Parse(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Array } arr) return null;
        var list = new List<PhoneLandmark>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !Point(item, "nose", out var n) || !Point(item, "left", out var l) || !Point(item, "right", out var r)) return null;
            list.Add(new PhoneLandmark(n, l, r));
        }
        return list.Count == 0 ? null : list;
    }

    private static bool Point(JsonElement item, string name, out float[] p)
    {
        p = [];
        if (!item.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) return false;
        var values = new float[3];
        var i = 0;
        foreach (var n in v.EnumerateArray())
        {
            if (n.ValueKind != JsonValueKind.Number || !n.TryGetSingle(out values[i]) || !float.IsFinite(values[i])) return false;
            i++;
        }
        p = values;
        return true;
    }

    // The phone's yaw per frame should follow the one measured in the picture (either sign). A flag for the admin, never a verdict.
    public static bool? Consistent(IReadOnlyList<PhoneLandmark>? phone, IReadOnlyList<DetectedFace?> faces, FaceStageOptions o)
    {
        if (phone is null || phone.Count != faces.Count) return null;
        var pairs = Enumerable.Range(0, faces.Count).Where(i => faces[i] is not null).Select(i => (Phone: phone[i].YawProxy, Frame: FaceGeometry.YawProxy(faces[i]!))).ToList();
        if (pairs.Count < 2) return null;
        var same = pairs.Max(p => Math.Abs(p.Phone - p.Frame));
        var mirrored = pairs.Max(p => Math.Abs(-p.Phone - p.Frame));
        return Math.Min(same, mirrored) <= o.LandmarkYawTolerance;
    }

    // Median nose protrusion of the phone's 3D points. Recorded and flagged only: the limit is not calibrated on real phones.
    public static float? MedianProtrusion(IReadOnlyList<PhoneLandmark>? phone)
    {
        if (phone is null || phone.Count == 0) return null;
        var sorted = phone.Select(p => p.Protrusion).OrderBy(x => x).ToList();
        var median = sorted[sorted.Count / 2];
        return float.IsFinite(median) ? median : null;
    }
}

public static class FaceSpoofRule
{
    public static bool Rejects(float meanLive, float screenSignalMax, FaceStageOptions o)
    {
        if (meanLive < o.RejectBelowSpoof) return true;
        return screenSignalMax >= o.ScreenSignalSuspect && meanLive < o.RejectBelowSpoof + o.SpoofSoftBand;
    }
}

public static class FaceEmbeddings
{
    // SFace's size only. The running size comes from the loaded embedder (IFaceEmbedder.Dimensions).
    public const int Dimensions = 128;
    public const int ByteLength = Dimensions * sizeof(float);

    public static float Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return -1f;
        float dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na <= 0 || nb <= 0 ? -1f : dot / (MathF.Sqrt(na) * MathF.Sqrt(nb));
    }

    public static float BestMatch(IReadOnlyList<float[]> frames, IReadOnlyList<float[]> photos)
    {
        var best = -1f;
        foreach (var f in frames)
            foreach (var p in photos)
                best = Math.Max(best, Cosine(f, p));
        return best;
    }

    public static byte[] ToBytes(float[] v)
    {
        var bytes = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    // Without dimensions any whole vector is read: the caller keeps it under its model key and never compares other lengths.
    public static float[]? FromBytes(byte[]? bytes, int? dimensions = null)
    {
        if (bytes is null || bytes.Length == 0 || bytes.Length % sizeof(float) != 0) return null;
        if (dimensions is { } expected && bytes.Length != expected * sizeof(float)) return null;
        var v = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, v, 0, bytes.Length);
        return v;
    }

    public static float[] Normalised(float[] v)
    {
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm <= 0 ? v : v.Select(x => x / norm).ToArray();
    }
}
