using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceModels;
using RentNearBy.Infrastructure.Services.FaceStages;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.FaceWorker;
using Microsoft.Extensions.Logging.Abstractions;

namespace RentNearBy.Api.Face;

// `dotnet RentNearBy.Api.dll face-bench --mode fake|real --pairs <dir> --out <dir> --onnx-threads 1,2,4 --workers 1..4 --repeat 3 [--checks N] [--fake-latency-ms N]`
public static class FaceBench
{
    public const string Command = "face-bench";

    public static async Task<int> RunAsync(string[] args)
    {
        var o = FaceBenchArgs.Parse(args);
        if (o.Error is not null)
        {
            Console.Error.WriteLine(o.Error);
            return 2;
        }
        var pairs = FaceBenchPairs.Read(o.PairsDir);
        var results = new List<FaceBenchRun>();
        foreach (var threads in o.OnnxThreads)
            foreach (var workers in o.Workers)
                for (var r = 1; r <= o.Repeat; r++)
                {
                    var run = await RunOneAsync(o, pairs, threads, workers, r);
                    if (run is null) return 2;
                    results.Add(run);
                    Console.WriteLine(run.ConsoleLine());
                }
        if (o.OutDir is not null) FaceBenchOutput.Write(o.OutDir, results);
        return 0;
    }

    private static async Task<FaceBenchRun?> RunOneAsync(FaceBenchArgs o, IReadOnlyList<FaceBenchPair> pairs, int threads, int workers, int repeat)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Face:OnnxThreads"] = threads.ToString(CultureInfo.InvariantCulture),
            ["Face:Role"] = FaceRoles.Worker,
            ["Face:Worker:Runner"] = o.Real ? FaceWorkerOptions.RunnerReal : FaceWorkerOptions.RunnerFake,
            ["Face:Worker:FakeLatencyMilliseconds"] = o.FakeLatencyMs.ToString(CultureInfo.InvariantCulture),
        }).Build();
        if (o.Real && pairs.Count == 0)
        {
            Console.Error.WriteLine("Real mode needs --pairs <dir> with pair_*/frames/*.jpg and pair_*/photo*.jpg.");
            return null;
        }
        var world = new FaceBenchWorld();
        var loadClock = Stopwatch.StartNew();
        var services = new ServiceCollection();
        services.AddOptions<FaceOptions>().Bind(config.GetSection(FaceOptions.Section));
        if (o.Real) services.AddFaceModels(config);
        await using var provider = services.BuildServiceProvider();
        IFaceStageRunner runner;
        if (o.Real)
        {
            var models = provider.GetRequiredService<IFaceModelSet>();
            runner = new FaceStageRunner(models, new FaceImageDecoder(), new BypassFaceIntegrityVerifier(), new FaceBenchFrames(world), new FaceBenchPhotos(world),
                new FaceBenchIndex(), FaceStageOptionsBinder.From(config), NullLogger<FaceStageRunner>.Instance);
        }
        else runner = new FakeFaceStageRunner(Options.Create(new FaceWorkerOptions { FakeLatencyMilliseconds = o.FakeLatencyMs }));
        var modelLoadMs = loadClock.Elapsed.TotalMilliseconds;

        var jobs = pairs.Count > 0 ? pairs.Count : o.Checks;
        var samples = new ConcurrentBag<FaceBenchSample>();
        var scores = new ConcurrentBag<FaceBenchScore>();
        var failures = 0;
        var next = -1;
        var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < jobs)
            {
                var pair = pairs.Count > 0 ? pairs[i] : null;
                var item = world.Item(pair);
                var clock = new FaceStageClock((stage, ms) => samples.Add(new FaceBenchSample(repeat, threads, workers, i, stage, ms)));
                var total = Stopwatch.StartNew();
                var outcome = "error";
                float match = 0, spoof = 0;
                try
                {
                    var result = await runner.RunAsync(item, clock, CancellationToken.None);
                    if (result is FaceStageOutcome.Passed p)
                    {
                        outcome = "pass";
                        match = p.Data.MatchScore;
                        spoof = p.Data.SpoofScore;
                    }
                    else if (result is FaceStageOutcome.Rejected rej) outcome = rej.ReasonCode;
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failures);
                }
                samples.Add(new FaceBenchSample(repeat, threads, workers, i, FaceWorkerMetrics.TotalStage, total.Elapsed.TotalMilliseconds));
                scores.Add(new FaceBenchScore(pair?.Id ?? $"synthetic_{i:D4}", pair?.Label ?? string.Empty, match, spoof, outcome));
            }
        })));
        wall.Stop();
        process.Refresh();
        var cpuSeconds = (process.TotalProcessorTime - cpuStart).TotalSeconds;
        return new FaceBenchRun(threads, workers, repeat, jobs, failures, wall.Elapsed.TotalSeconds, cpuSeconds / Math.Max(1, jobs),
            process.PeakWorkingSet64 / 1024.0 / 1024.0, modelLoadMs, samples.ToArray(), scores.ToArray());
    }
}

internal sealed class FaceBenchWorld
{
    private readonly ConcurrentDictionary<Guid, FaceBenchPair> _pairs = new();

    public FaceBenchPair? PairOf(Guid userId) => _pairs.GetValueOrDefault(userId);

    public FaceWorkItem Item(FaceBenchPair? pair)
    {
        var user = Guid.NewGuid();
        var checkId = Guid.NewGuid();
        var session = Guid.NewGuid();
        var framesDir = pair is null ? null : Path.Combine(pair.Dir, "frames");
        var frames = framesDir is not null && Directory.Exists(framesDir) ? Directory.GetFiles(framesDir, "*.jpg").Order(StringComparer.Ordinal).ToArray() : [];
        if (pair is not null) _pairs[user] = pair;
        var payload = JsonSerializer.Serialize(new { userId = user, sessionId = session, nonce = "bench", frameHash = "bench", steps = new[] { "blink", "turn_left" }, integrityToken = "bench", stepTimingsMs = new[] { 1500, 1500 } });
        return new FaceWorkItem(checkId, user, $"{session:D}:1", "blink,turn_left", 2, frames.Length, frames, null, 1f, 1f, 10, false, 1, DateTime.UtcNow, payload, pair?.Dir);
    }
}

internal sealed class FaceBenchFrames(FaceBenchWorld world) : IFacePhotoStore
{
    public async Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default)
        => world.PairOf(userId) is { } pair && Path.GetFullPath(publicId).StartsWith(Path.GetFullPath(pair.Dir), StringComparison.Ordinal) ? await File.ReadAllBytesAsync(publicId, ct) : null;

    public Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default) => throw new NotSupportedException();
    public string SignedUrl(Guid userId, string publicId) => throw new NotSupportedException();
    public Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DeleteAsync(string publicId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> PingAsync() => throw new NotSupportedException();
}

internal sealed class FaceBenchPhotos(FaceBenchWorld world) : IFaceProfilePhotos
{
    public async Task<IReadOnlyList<FaceProfilePhoto>> LoadAsync(Guid userId, int max, CancellationToken ct = default)
    {
        var pair = world.PairOf(userId);
        if (pair is null) return [];
        var files = Directory.GetFiles(pair.Dir, "photo*.jpg").Order(StringComparer.Ordinal).Take(max);
        return await Task.WhenAll(files.Select(async f => new FaceProfilePhoto(Guid.NewGuid(), await File.ReadAllBytesAsync(f, ct))));
    }
}

internal sealed class FaceBenchIndex : IFaceEmbeddingIndex
{
    public Task<DuplicateScan> FindAsync(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, CancellationToken ct = default)
        => Task.FromResult(new DuplicateScan(null, true));

    public void Add(Guid userId, string modelKey, float[] vector) { }
}

public sealed record FaceBenchSample(int Repeat, int OnnxThreads, int Workers, int Check, string Stage, double Ms);

public sealed record FaceBenchScore(string PairId, string Label, float Match, float Spoof, string Outcome);

public sealed record FaceBenchPair(string Id, string Dir, string Label);

public sealed record FaceBenchStage(string Stage, double P50, double P95, double P99, double Max);

public sealed record FaceBenchRun(
    int OnnxThreads, int Workers, int Repeat, int Checks, int Failures, double WallSeconds, double CpuSecondsPerCheck, double PeakRssMb, double ModelLoadMs,
    IReadOnlyList<FaceBenchSample> Samples, IReadOnlyList<FaceBenchScore> Scores)
{
    public double ChecksPerSecond => WallSeconds <= 0 ? 0 : Checks / WallSeconds;

    public IReadOnlyList<FaceBenchStage> StageTable()
        => Samples.GroupBy(s => s.Stage).OrderBy(g => g.Key == FaceWorkerMetrics.TotalStage ? 1 : 0).ThenBy(g => g.Key).Select(g =>
        {
            var sorted = g.Select(s => s.Ms).Order().ToArray();
            return new FaceBenchStage(g.Key, LatencyWindow.NearestRank(sorted, 0.50), LatencyWindow.NearestRank(sorted, 0.95), LatencyWindow.NearestRank(sorted, 0.99), sorted[^1]);
        }).ToList();

    public string ConsoleLine()
    {
        var total = StageTable().FirstOrDefault(s => s.Stage == FaceWorkerMetrics.TotalStage);
        return string.Create(CultureInfo.InvariantCulture,
            $"threads={OnnxThreads} workers={Workers} run={Repeat} checks={Checks} failures={Failures} {ChecksPerSecond:F2} checks/s T={CpuSecondsPerCheck:F3} cpu-s rss={PeakRssMb:F0} MB load={ModelLoadMs:F0} ms total p50={total?.P50:F0} p95={total?.P95:F0} p99={total?.P99:F0} ms");
    }
}

public sealed record FaceBenchArgs(
    bool Real, string? PairsDir, string? OutDir, IReadOnlyList<int> OnnxThreads, IReadOnlyList<int> Workers, int Repeat, int Checks, int FakeLatencyMs, string? Error)
{
    public static FaceBenchArgs Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rest = args.Skip(args.Length > 0 && args[0] == FaceBench.Command ? 1 : 0).ToArray();
        for (var i = 0; i < rest.Length; i++)
        {
            if (!rest[i].StartsWith("--", StringComparison.Ordinal)) return Fail($"Unexpected argument '{rest[i]}'.");
            if (i + 1 >= rest.Length) return Fail($"{rest[i]} needs a value.");
            map[rest[i][2..]] = rest[++i];
        }
        var mode = map.GetValueOrDefault("mode", "fake").ToLowerInvariant();
        if (mode is not ("fake" or "real")) return Fail("--mode must be fake or real.");
        if (!TryList(map.GetValueOrDefault("onnx-threads", "1"), out var threads)) return Fail("--onnx-threads must be a list like 1,2,4.");
        if (!TryList(map.GetValueOrDefault("workers", "1"), out var workers)) return Fail("--workers must be a list (1,2,4) or a range (1..4).");
        if (!int.TryParse(map.GetValueOrDefault("repeat", "1"), out var repeat) || repeat < 1) return Fail("--repeat must be 1 or more.");
        if (!int.TryParse(map.GetValueOrDefault("checks", "100"), out var checks) || checks < 1) return Fail("--checks must be 1 or more.");
        if (!int.TryParse(map.GetValueOrDefault("fake-latency-ms", "50"), out var latency) || latency < 0) return Fail("--fake-latency-ms must be 0 or more.");
        return new FaceBenchArgs(mode == "real", map.GetValueOrDefault("pairs"), map.GetValueOrDefault("out"), threads, workers, repeat, checks, latency, null);
    }

    public static bool TryList(string text, out IReadOnlyList<int> values)
    {
        values = [];
        var list = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = part.Split("..");
            if (range.Length == 2 && int.TryParse(range[0], out var from) && int.TryParse(range[1], out var to) && from >= 1 && to >= from && to - from < 256)
                list.AddRange(Enumerable.Range(from, to - from + 1));
            else if (range.Length == 1 && int.TryParse(part, out var one) && one >= 1) list.Add(one);
            else return false;
        }
        if (list.Count == 0) return false;
        values = list;
        return true;
    }

    private static FaceBenchArgs Fail(string error) => new(false, null, null, [1], [1], 1, 1, 0, error);
}

public static class FaceBenchPairs
{
    public static IReadOnlyList<FaceBenchPair> Read(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return [];
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var file = Path.Combine(dir, "labels.csv");
        if (File.Exists(file))
            foreach (var line in File.ReadLines(file).Skip(1))
            {
                var cells = line.Split(',');
                if (cells.Length >= 2) labels[cells[0].Trim()] = cells[1].Trim();
            }
        return Directory.GetDirectories(dir, "pair_*").Order(StringComparer.Ordinal)
            .Select(d => new FaceBenchPair(Path.GetFileName(d), d, labels.GetValueOrDefault(Path.GetFileName(d), string.Empty))).ToList();
    }
}

public static class FaceBenchOutput
{
    public static void Write(string dir, IReadOnlyList<FaceBenchRun> runs)
    {
        Directory.CreateDirectory(dir);
        var stages = new StringBuilder("repeat,onnx_threads,workers,check,stage,ms\n");
        foreach (var s in runs.SelectMany(r => r.Samples))
            stages.Append(string.Create(CultureInfo.InvariantCulture, $"{s.Repeat},{s.OnnxThreads},{s.Workers},{s.Check},{s.Stage},{s.Ms:F2}\n"));
        File.WriteAllText(Path.Combine(dir, "bench_stages.csv"), stages.ToString());

        var scores = new StringBuilder("pair_id,label,match,spoof,outcome\n");
        foreach (var s in runs.SelectMany(r => r.Scores))
            scores.Append(string.Create(CultureInfo.InvariantCulture, $"{s.PairId},{s.Label},{s.Match:F4},{s.Spoof:F4},{s.Outcome}\n"));
        File.WriteAllText(Path.Combine(dir, "bench_scores.csv"), scores.ToString());

        var summary = runs.Select(r => new
        {
            r.OnnxThreads, r.Workers, r.Repeat, r.Checks, r.Failures,
            wallSeconds = Math.Round(r.WallSeconds, 3), checksPerSecond = Math.Round(r.ChecksPerSecond, 3),
            cpuSecondsPerCheck = Math.Round(r.CpuSecondsPerCheck, 4), peakRssMb = Math.Round(r.PeakRssMb, 1), modelLoadMs = Math.Round(r.ModelLoadMs, 1),
            stages = r.StageTable().Select(s => new { s.Stage, p50 = Math.Round(s.P50, 2), p95 = Math.Round(s.P95, 2), p99 = Math.Round(s.P99, 2), max = Math.Round(s.Max, 2) }),
        });
        File.WriteAllText(Path.Combine(dir, "bench_summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    }
}
