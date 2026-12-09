using RentNearBy.Api.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// BE-16/19 stage-timing harness (fake mode runs here; real mode needs the stage lane's runner and the models: UNRUN).
public class FaceBenchTests
{
    [Theory]
    [InlineData("1,2,4", new[] { 1, 2, 4 })]
    [InlineData("1..3", new[] { 1, 2, 3 })]
    [InlineData("2, 4..5", new[] { 2, 4, 5 })]
    public void Lists_and_ranges_parse(string text, int[] expected)
    {
        Assert.True(FaceBenchArgs.TryList(text, out var values));
        Assert.Equal(expected, values);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("3..1")]
    [InlineData("a")]
    [InlineData("1..9999")]
    public void Bad_lists_are_refused(string text) => Assert.False(FaceBenchArgs.TryList(text, out _));

    [Fact]
    public void Arguments_are_validated()
    {
        var ok = FaceBenchArgs.Parse(["face-bench", "--mode", "fake", "--onnx-threads", "1,2", "--workers", "1..2", "--repeat", "2", "--checks", "5", "--out", "x"]);
        Assert.Null(ok.Error);
        Assert.False(ok.Real);
        Assert.Equal([1, 2], ok.Workers);
        Assert.NotNull(FaceBenchArgs.Parse(["face-bench", "--mode", "slow"]).Error);
        Assert.NotNull(FaceBenchArgs.Parse(["face-bench", "--repeat", "0"]).Error);
        Assert.NotNull(FaceBenchArgs.Parse(["face-bench", "--workers"]).Error);
        Assert.NotNull(FaceBenchArgs.Parse(["face-bench", "stray"]).Error);
    }

    [Fact]
    public async Task The_fake_run_writes_the_three_files_and_only_ids_scores_and_times()
    {
        var dir = Path.Combine(Path.GetTempPath(), "face-bench-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exit = await FaceBench.RunAsync(["face-bench", "--mode", "fake", "--workers", "1..2", "--checks", "6", "--fake-latency-ms", "12", "--out", dir]);
            Assert.Equal(0, exit);
            var stages = File.ReadAllLines(Path.Combine(dir, "bench_stages.csv"));
            Assert.Equal("repeat,onnx_threads,workers,check,stage,ms", stages[0]);
            foreach (var stage in FakeFaceStageRunner.Stages.Append("total")) Assert.Contains(stages, l => l.Split(',')[4] == stage);
            Assert.Equal(2 * 6 * (FakeFaceStageRunner.Stages.Count + 1), stages.Length - 1);
            var scores = File.ReadAllLines(Path.Combine(dir, "bench_scores.csv"));
            Assert.Equal("pair_id,label,match,spoof,outcome", scores[0]);
            Assert.Equal(12, scores.Length - 1);
            Assert.All(scores.Skip(1), l => Assert.StartsWith("synthetic_", l));
            var summary = File.ReadAllText(Path.Combine(dir, "bench_summary.json"));
            Assert.Contains("checksPerSecond", summary);
            Assert.Contains("cpuSecondsPerCheck", summary);
            Assert.Contains("peakRssMb", summary);
            Assert.Contains("modelLoadMs", summary);
            Assert.DoesNotContain("embedding", summary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Pairs_are_read_with_their_labels_and_only_the_pair_id_is_reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "face-pairs-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(root, "out");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "pair_001"));
            Directory.CreateDirectory(Path.Combine(root, "pair_002"));
            File.WriteAllText(Path.Combine(root, "labels.csv"), "pair_id,label\npair_001,genuine\npair_002,spoof\n");
            var exit = await FaceBench.RunAsync(["face-bench", "--pairs", root, "--out", outDir, "--fake-latency-ms", "0"]);
            Assert.Equal(0, exit);
            var scores = File.ReadAllLines(Path.Combine(outDir, "bench_scores.csv")).Skip(1).OrderBy(l => l).ToArray();
            Assert.StartsWith("pair_001,genuine,", scores[0]);
            Assert.StartsWith("pair_002,spoof,", scores[1]);
            Assert.DoesNotContain(root, string.Join('\n', scores));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Real_mode_without_pairs_exits_2_instead_of_faking_numbers()
    {
        Assert.Equal(2, await FaceBench.RunAsync(["face-bench", "--mode", "real", "--checks", "1"]));
    }

    [Fact]
    public void Percentiles_use_the_nearest_rank()
    {
        var sorted = Enumerable.Range(1, 100).Select(i => (double)i).ToArray();
        Assert.Equal(50, LatencyWindow.NearestRank(sorted, 0.50));
        Assert.Equal(95, LatencyWindow.NearestRank(sorted, 0.95));
        Assert.Equal(99, LatencyWindow.NearestRank(sorted, 0.99));
        Assert.Equal(0, LatencyWindow.NearestRank([], 0.5));
        var window = new LatencyWindow(4);
        foreach (var v in new double[] { 1, 2, 3, 4, 100, 200 }) window.Add(v);
        Assert.Equal(200, window.Percentiles().P99);
        Assert.Equal(4, window.Percentiles().P50);
    }
}
