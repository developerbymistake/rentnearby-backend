namespace RentNearBy.Core.Models.Face;

public static class FaceRoles
{
    public const string Api = "api";
    public const string Worker = "worker";
    public const string Both = "both";

    public static readonly IReadOnlyList<string> All = [Api, Worker, Both];

    public static bool RunsApi(string role) => role is Api or Both;

    public static bool RunsWorker(string role) => role is Worker or Both;
}

// The Face:* block. Every number is a PLACEHOLDER to be measured in B0 (spec 12.12), not a measured figure.
// Face:Store:* belongs to the picture store (FaceStoreOptions) and is not bound here.
public sealed class FaceOptions
{
    public const string Section = "Face";

    public bool Enabled { get; set; }
    public string Role { get; set; } = FaceRoles.Api;
    public string RequiredIntegrity { get; set; } = "MEETS_DEVICE_INTEGRITY";
    public bool LoadTestBypassIntegrity { get; set; }

    // TEMPORARY for owner testing (owner order 2026-12-11: 200). Real values 3, 6, 6, 30, 10 come back on his word, before go-live.
    public int TriesPerDay { get; set; } = 200;
    public int SessionsPerHour { get; set; } = 200;
    public int DevicePer24Hours { get; set; } = 200;
    public int IpPerHour { get; set; } = 200;
    public int BadRequestsPerHour { get; set; } = 200;

    public int SessionTtlSeconds { get; set; } = 300;
    public int NonceTtlSeconds { get; set; } = 120;

    public int FrameMin { get; set; } = 3;
    public int FrameMax { get; set; } = 5;
    public int FrameMaxBytes { get; set; } = FaceBodyLimits.FramesTotalBytes;
    public int FrameMinEdgePx { get; set; } = 160;
    public int FrameMaxEdgePx { get; set; } = 2048;
    public int MetaMaxBytes { get; set; } = 32 * 1024;
    public int MaxAccuracyMeters { get; set; } = 5000;

    public int QueueMax { get; set; } = 2000;
    public int BusyRetryAfterSeconds { get; set; } = 60;
    public int FrameStoreSeconds { get; set; } = 45;
    public int TriesRetryAfterSeconds { get; set; } = 3600;
    public int QueueDepthCacheMilliseconds { get; set; } = 1500;

    public int FlagCacheSeconds { get; set; } = 5;
    public int ResultTtlSeconds { get; set; } = 600;
    public int PayloadTtlSeconds { get; set; } = 3600;

    public int WorkerCount { get; set; } = 2;
    public int OnnxThreads { get; set; } = 1;
    public int AdminPushMinIntervalSeconds { get; set; } = 300;

    public string DeviceSalt { get; set; } = "bakhli-face-device";
}

public static class FaceBodyLimits
{
    public const int FramesTotalBytes = 1024 * 1024;
    public const long MaxRequestBytes = FramesTotalBytes + 128 * 1024;
    public const long SessionBodyBytes = 1024;
}

public static class FaceOptionsRules
{
    public static IReadOnlyList<string> Problems(FaceOptions o, string? environmentName)
    {
        var problems = new List<string>();
        var production = string.IsNullOrWhiteSpace(environmentName)
            || string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase);
        if (o.LoadTestBypassIntegrity && production)
            problems.Add("Face:LoadTestBypassIntegrity must be off in Production.");
        if (!FaceRoles.All.Contains(o.Role)) problems.Add("Face:Role must be api, worker or both.");
        if (o.FrameMin < 1 || o.FrameMax < o.FrameMin || o.FrameMax > 8) problems.Add("Face:FrameMin and Face:FrameMax are not a valid range.");
        if (o.FrameMaxBytes < 50 * 1024 || o.FrameMaxBytes > FaceBodyLimits.FramesTotalBytes) problems.Add("Face:FrameMaxBytes is out of range.");
        if (o.TriesPerDay < 1 || o.SessionsPerHour < 1 || o.DevicePer24Hours < 1 || o.IpPerHour < 1 || o.BadRequestsPerHour < 1)
            problems.Add("Face limits must be at least 1.");
        if (o.NonceTtlSeconds < 30 || o.SessionTtlSeconds < o.NonceTtlSeconds) problems.Add("Face:NonceTtlSeconds / Face:SessionTtlSeconds are not valid.");
        if (o.QueueMax < 1 || o.BusyRetryAfterSeconds < 1 || o.FlagCacheSeconds < 1 || o.ResultTtlSeconds < 30 || o.PayloadTtlSeconds < 60)
            problems.Add("Face queue and cache values are not valid.");
        if (o.FrameMinEdgePx < 32 || o.FrameMaxEdgePx < o.FrameMinEdgePx) problems.Add("Face frame edge limits are not valid.");
        if (string.IsNullOrWhiteSpace(o.DeviceSalt)) problems.Add("Face:DeviceSalt is empty.");
        return problems;
    }
}
