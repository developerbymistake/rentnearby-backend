namespace RentNearBy.Core.Models.Face;

// Face:Worker:* of the worker role. Every number is a PLACEHOLDER to be measured in B0 (spec 12.12), not a measured figure.
public sealed class FaceWorkerOptions
{
    public const string Section = "Face:Worker";
    public const string RunnerFake = "fake";
    public const string RunnerReal = "real";

    public string Runner { get; set; } = RunnerReal;
    public int IdlePollMilliseconds { get; set; } = 1000;
    public int PausedPollSeconds { get; set; } = 5;
    public int DbBackoffMaxSeconds { get; set; } = 30;
    public int CheckTimeoutSeconds { get; set; } = 90;
    public int StaleRunningSeconds { get; set; } = 300;
    public int SweepEverySeconds { get; set; } = 30;
    public int SweepBatch { get; set; } = 50;
    public int MaxAttempts { get; set; } = 2;
    // Wait before a failed run is claimed again: delay x runs used so far. 0 = at once.
    public int RetryDelaySeconds { get; set; } = 30;
    public int QueuedMaxSeconds { get; set; } = 600;
    public int WriteRetryMilliseconds { get; set; } = 1000;
    public int ReviewDays { get; set; } = 7;
    public int StatsEverySeconds { get; set; } = 60;
    public int ShutdownGraceSeconds { get; set; } = 20;

    public int FakeLatencyMilliseconds { get; set; } = 50;
    public double FakeFailureRate { get; set; }
    public double FakeRejectRate { get; set; }
}

public static class FaceWorkerOptionsRules
{
    public static IReadOnlyList<string> Problems(FaceWorkerOptions o, string? environmentName)
    {
        var problems = new List<string>();
        var production = string.IsNullOrWhiteSpace(environmentName)
            || string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase);
        if (o.Runner is not (FaceWorkerOptions.RunnerFake or FaceWorkerOptions.RunnerReal)) problems.Add("Face:Worker:Runner must be fake or real.");
        if (o.Runner == FaceWorkerOptions.RunnerFake && production) problems.Add("Face:Worker:Runner=fake must be off in Production.");
        if (o.IdlePollMilliseconds < 50 || o.PausedPollSeconds < 1 || o.DbBackoffMaxSeconds < 1) problems.Add("Face:Worker poll values are not valid.");
        if (o.CheckTimeoutSeconds < 1 || o.StaleRunningSeconds <= o.CheckTimeoutSeconds) problems.Add("Face:Worker:StaleRunningSeconds must be above CheckTimeoutSeconds.");
        if (o.SweepEverySeconds < 1 || o.SweepBatch < 1 || o.StatsEverySeconds < 1 || o.ShutdownGraceSeconds < 0) problems.Add("Face:Worker sweep values are not valid.");
        if (o.MaxAttempts is < 1 or > 5) problems.Add("Face:Worker:MaxAttempts must be 1 to 5.");
        if (o.RetryDelaySeconds is < 0 or > 600) problems.Add("Face:Worker:RetryDelaySeconds must be 0 to 600.");
        if (o.QueuedMaxSeconds < o.StaleRunningSeconds) problems.Add("Face:Worker:QueuedMaxSeconds must be at least StaleRunningSeconds.");
        if (o.ReviewDays is < 1 or > 30) problems.Add("Face:Worker:ReviewDays must be 1 to 30.");
        if (o.FakeFailureRate is < 0 or > 1 || o.FakeRejectRate is < 0 or > 1) problems.Add("Face:Worker fake rates must be 0 to 1.");
        return problems;
    }
}
