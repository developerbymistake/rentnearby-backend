namespace RentNearBy.Core.Models.Face;

public sealed class FaceStageOptions
{
    public const string Section = "Face";

    // RejectBelowMatch and DuplicateAbove are SFace values; readers use IFaceModelSet.MatchThreshold / DuplicateThreshold.
    public float RejectBelowMatch { get; set; } = 0.363f;
    public float RejectBelowSpoof { get; set; } = 0.5f;
    public float SpoofSoftBand { get; set; } = 0.1f;
    // Duplicate search: stricter than the 1:1 match (flag only, never a reject).
    public float DuplicateAbove { get; set; } = 0.5f;
    // Wall-clock budget of one duplicate scan; a scan that runs out is logged and ends without a flag (never a reject).
    public int DuplicateScanBudgetMs { get; set; } = 250;
    public int DuplicateMaxVectors { get; set; } = 1_000_000;
    public int DuplicateReloadSeconds { get; set; } = 60;

    public int MinGoodFrames { get; set; } = 2;
    public float MinFaceEdgeRatio { get; set; } = 0.25f;
    public float MinSharpness { get; set; } = 40f;
    public float MinBrightness { get; set; } = 45f;
    public float MaxBrightness { get; set; } = 230f;
    public float MinFaceScore { get; set; } = 0.6f;
    // A face in a profile photo narrower than this share of the widest face there is background (0 = every face counts). Chosen, not measured.
    public float ProfileFaceMinWidthRatio { get; set; } = 0.5f;

    public int StepMinMs { get; set; } = 300;
    public int StepMaxMs { get; set; } = 20_000;
    public float MinYawSpan { get; set; } = 0.15f;
    public int StillFrameMaxHamming { get; set; } = 1;
    public float LandmarkYawTolerance { get; set; } = 0.35f;
    public float FlatnessMinProtrusion { get; set; } = 0.05f;
    public float ScreenSignalSuspect { get; set; } = 0.7f;
    public int SpoofFramesMax { get; set; } = 3;
    public int MatchFramesMax { get; set; } = 2;
    public int ProfilePhotosMax { get; set; } = 3;
    public int KeepFramesMax { get; set; } = 3;

    public int IntegrityCallSeconds { get; set; } = 10;
    public int DecodeMaxEdgePx { get; set; } = 640;
}

public static class FaceStageRules
{
    public static IReadOnlyList<string> Problems(FaceStageOptions o)
    {
        var p = new List<string>();
        static bool Unit(float v) => v is >= 0f and <= 1f;
        if (!Unit(o.RejectBelowMatch) || !Unit(o.RejectBelowSpoof) || !Unit(o.DuplicateAbove) || !Unit(o.SpoofSoftBand) || !Unit(o.ScreenSignalSuspect) || !Unit(o.MinFaceScore) || !Unit(o.MinFaceEdgeRatio) || !Unit(o.ProfileFaceMinWidthRatio))
            p.Add("Face match, spoof, duplicate, screen, face-size and face-width values must be between 0 and 1.");
        if (o.DuplicateAbove < o.RejectBelowMatch) p.Add("Face:DuplicateAbove must not be below Face:RejectBelowMatch.");
        if (o.DuplicateScanBudgetMs < 1 || o.DuplicateMaxVectors < 1 || o.DuplicateReloadSeconds < 1) p.Add("Face duplicate scan values must be at least 1.");
        if (o.MinGoodFrames < 1 || o.SpoofFramesMax < 1 || o.MatchFramesMax < 1 || o.ProfilePhotosMax < 1 || o.KeepFramesMax < 1 || o.KeepFramesMax > 5)
            p.Add("Face frame counts are not valid.");
        if (o.MinSharpness < 0 || o.MinBrightness < 0 || o.MaxBrightness <= o.MinBrightness || o.MaxBrightness > 255) p.Add("Face brightness and sharpness limits are not valid.");
        if (o.StepMinMs < 0 || o.StepMaxMs <= o.StepMinMs) p.Add("Face step time limits are not valid.");
        if (o.MinYawSpan < 0 || o.LandmarkYawTolerance <= 0 || o.StillFrameMaxHamming is < 0 or > 64) p.Add("Face challenge limits are not valid.");
        if (o.IntegrityCallSeconds < 1 || o.DecodeMaxEdgePx < 160 || o.DecodeMaxEdgePx > 2048) p.Add("Face stage timeouts or decode size are not valid.");
        return p;
    }
}
