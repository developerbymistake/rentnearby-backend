using Microsoft.Extensions.Configuration;

namespace RentNearBy.Infrastructure.Services.PhotoSafety;

// PhotoSafety:* . No model folder = the check is off. A set folder that cannot be used = uploads are refused with a retry message.
public sealed class PhotoSafetyOptions
{
    public const string Section = "PhotoSafety";
    public const string DirEnvironmentVariable = "PHOTO_SAFETY_MODEL_DIR";
    public const string ManifestFileName = "photo_safety.json";

    public string ModelDir { get; set; } = string.Empty;
    // A photo is refused when P(medium) + P(high) is this much or more.
    public double Threshold { get; set; } = 0.40;
    public int OnnxThreads { get; set; } = 2;
    // Checks that run at once. Each one uses OnnxThreads cores.
    public int Concurrency { get; set; } = 1;
    // Wait for a free slot, then the check itself. Together they stay under the app's 15 s upload wait.
    public int QueueWaitSeconds { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 8;

    public static PhotoSafetyOptions From(IConfiguration configuration)
    {
        var o = new PhotoSafetyOptions();
        configuration.GetSection(Section).Bind(o);
        if (string.IsNullOrWhiteSpace(o.ModelDir)) o.ModelDir = configuration[DirEnvironmentVariable] ?? string.Empty;
        o.ModelDir = o.ModelDir.Trim();
        var problems = o.Problems();
        if (problems.Count > 0) throw new InvalidOperationException(string.Join(" ", problems));
        return o;
    }

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!(Threshold > 0 && Threshold <= 1)) problems.Add("PhotoSafety:Threshold must be above 0 and at most 1.");
        if (OnnxThreads is < 1 or > 32) problems.Add("PhotoSafety:OnnxThreads must be 1 to 32.");
        if (Concurrency is < 1 or > 16) problems.Add("PhotoSafety:Concurrency must be 1 to 16.");
        if (QueueWaitSeconds is < 0 or > 60) problems.Add("PhotoSafety:QueueWaitSeconds must be 0 to 60.");
        if (TimeoutSeconds is < 1 or > 60) problems.Add("PhotoSafety:TimeoutSeconds must be 1 to 60.");
        return problems;
    }
}
