using RentNearBy.Tests.Face;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.FaceGaps;

public class FaceLogScrubScopeTests
{
    private static string Root => CompletionCounterGuardTests.Root();

    private static readonly string[] FaceFolders =
    [
        Path.Combine("RentNearBy.Infrastructure", "Services", "FaceApi"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "FaceAdmin"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "FaceModels"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "FacePhotos"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "FaceStages"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "FaceWorker"),
        Path.Combine("RentNearBy.Api", "Face"),
        Path.Combine("RentNearBy.Api", "Handlers", "Face"),
    ];

    private static readonly string[] FaceNamedFiles =
    [
        Path.Combine("RentNearBy.Api", "Handlers", "AdminFaceHandlers.cs"),
        Path.Combine("RentNearBy.Api", "Handlers", "AdminFaceReviewHandlers.cs"),
        Path.Combine("RentNearBy.Api", "Handlers", "AdminFeatureSwitch.cs"),
        Path.Combine("RentNearBy.Api", "Endpoints", "AdminFaceReviewEndpoints.cs"),
        Path.Combine("RentNearBy.Api", "Endpoints", "FaceEndpoints.cs"),
        Path.Combine("RentNearBy.Api", "Filters", "FaceBodyLimit.cs"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "Social", "FaceGate.cs"),
        Path.Combine("RentNearBy.Infrastructure", "Services", "Photos", "UserPhotosService.cs"),
    ];

    private static IEnumerable<string> Files()
    {
        foreach (var folder in FaceFolders)
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories))
                yield return file;
        foreach (var file in FaceNamedFiles) yield return Path.Combine(Root, file);
    }

    [Fact]
    public void Every_file_of_the_face_folders_logs_no_path_url_token_embedding_or_coordinate()
    {
        var bad = Files().SelectMany(f => FaceLogScrubTests.Violations(File.ReadAllText(f)).Select(v => $"{Path.GetFileName(f)}: {v.Trim()}")).ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    [Fact]
    public void The_wider_scan_reaches_the_integrity_model_and_store_files_the_name_scan_misses()
    {
        var names = Files().Select(Path.GetFileName).ToHashSet();
        foreach (var expected in new[] { "PlayIntegrityClient.cs", "PlayIntegrityEvaluator.cs", "OnnxModels.cs", "YuNetDecoder.cs", "MemoryFaceSessionStore.cs", "RedisFaceSessionStore.cs", "StageBench.cs", "AdminFaceHandlers.cs" })
            Assert.Contains(expected, names);
        var nameScan = FaceLogScrubTests.FaceFiles().Select(Path.GetFileName).ToHashSet();
        Assert.Contains("PlayIntegrityClient.cs", names.Except(nameScan));
    }

    [Fact]
    public void The_wider_scan_is_not_vacuous()
    {
        var calls = Files().Sum(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"\.Log(Warning|Information|Error|Debug)\(").Count);
        Assert.True(calls >= 15, $"expected the face log calls, found {calls}");
    }

    [Fact]
    public void No_face_file_except_the_bench_tool_writes_to_the_console_or_the_debug_output()
    {
        // StageBench is the offline CLI (its console output is pinned by FaceBenchTests: ids, scores and times only).
        foreach (var file in Files().Where(f => Path.GetFileName(f) != "StageBench.cs"))
        {
            var src = File.ReadAllText(file);
            Assert.DoesNotContain("Console.Write", src);
            Assert.DoesNotContain("Debug.WriteLine", src);
        }
    }
}
