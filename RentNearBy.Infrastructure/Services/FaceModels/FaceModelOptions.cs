using Microsoft.Extensions.Options;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceModels;

// Face:Models:* . Every threshold is a PLACEHOLDER to measure in B0 (spec 12.12), the vendor demo defaults, not our figures.
// Thread count is Face:OnnxThreads (FaceOptions), not repeated here.
public sealed class FaceModelOptions
{
    public const string Section = "Face:Models";
    public const string DirEnvironmentVariable = "FACE_MODEL_DIR";
    public const string ManifestFileName = "models.json";

    public string Dir { get; set; } = string.Empty;
    public float DetectScoreThreshold { get; set; } = 0.7f;
    public float DetectNmsThreshold { get; set; } = 0.3f;
    public int DetectMaxFaces { get; set; } = 5;
    // Picture size of the second detection pass, run when the first finds nothing (1 = no second pass). Chosen, not measured.
    public float DetectRetryShrink { get; set; } = 0.5f;

    public bool UseFake { get; set; }
    public int FakeLatencyMilliseconds { get; set; }
    public double FakeFailureRate { get; set; }
    public float FakeLiveScore { get; set; } = 0.95f;

    public string ResolvedDir() => !string.IsNullOrWhiteSpace(Dir) ? Dir : Environment.GetEnvironmentVariable(DirEnvironmentVariable) ?? string.Empty;
}

public static class FaceModelOptionsRules
{
    public static IReadOnlyList<string> Problems(FaceModelOptions o, string? environmentName)
    {
        var problems = new List<string>();
        var production = string.IsNullOrWhiteSpace(environmentName)
            || string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase);
        if (o.UseFake && production) problems.Add("Face:Models:UseFake must be off in Production.");
        if (o.DetectScoreThreshold is <= 0f or >= 1f) problems.Add("Face:Models:DetectScoreThreshold must be between 0 and 1.");
        if (o.DetectNmsThreshold is <= 0f or >= 1f) problems.Add("Face:Models:DetectNmsThreshold must be between 0 and 1.");
        if (o.DetectRetryShrink is not (> 0f and <= 1f)) problems.Add("Face:Models:DetectRetryShrink must be above 0 and at most 1.");
        if (o.DetectMaxFaces < 1 || o.DetectMaxFaces > 50) problems.Add("Face:Models:DetectMaxFaces is out of range.");
        if (o.FakeLatencyMilliseconds < 0 || o.FakeFailureRate is < 0 or > 1) problems.Add("Face:Models fake values are not valid.");
        return problems;
    }
}

public sealed class FaceModelOptionsValidation(Microsoft.Extensions.Hosting.IHostEnvironment environment) : IValidateOptions<FaceModelOptions>
{
    public ValidateOptionsResult Validate(string? name, FaceModelOptions options)
    {
        var problems = FaceModelOptionsRules.Problems(options, environment.EnvironmentName);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}

public sealed class FaceModelException(string message, Exception? inner = null) : Exception(message, inner);
