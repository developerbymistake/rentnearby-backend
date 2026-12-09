using System.Text.RegularExpressions;

namespace RentNearBy.Tests.Face;

// BE-36 / N-10: the face path never logs frames, embeddings, picture paths or URLs, signed URLs, tokens or coordinates.
// Source scan of every face file (the ones that exist when the test runs, so later lanes are covered too).
public class FaceLogScrubTests
{
    private static readonly Regex LogCall = new(@"\b(?:\w*logger\w*|_?log)\s*\.\s*Log(?:Trace|Debug|Information|Warning|Error|Critical)\s*\((.*?)\)\s*;", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex Forbidden = new(
        @"(?<![A-Za-z])(path|paths|url|urls|token|tokens|embedding|framepaths|selfie|selfiepath|signedurl|bytes|latitude|longitude|lat|lng|coords|coordinates|publicid|devicehash|authorization)(?![a-z])",
        RegexOptions.IgnoreCase);

    internal static IEnumerable<string> FaceFiles()
    {
        var root = RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();
        var sep = Path.DirectorySeparatorChar;
        return new[] { "RentNearBy.Api", "RentNearBy.Infrastructure" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}Migrations{sep}"))
            .Where(f => Path.GetFileName(f).StartsWith("Face", StringComparison.Ordinal) || f.Contains($"{sep}FacePhotos{sep}"));
    }

    internal static IEnumerable<string> Violations(string source)
        => LogCall.Matches(source).Select(m => m.Groups[1].Value).Where(args => Forbidden.IsMatch(StripCalls(args)));

    private static string StripCalls(string args) => Regex.Replace(args, @"\w+\.(Count|Length)\b", "n");

    [Fact]
    public void No_face_log_call_takes_a_picture_path_url_token_embedding_or_coordinate()
    {
        var bad = FaceFiles().SelectMany(f => Violations(File.ReadAllText(f)).Select(v => $"{Path.GetFileName(f)}: {v.Trim()}")).ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    [Fact]
    public void The_scan_is_not_vacuous_it_finds_the_face_log_calls_and_flags_a_leaky_one()
    {
        var found = FaceFiles().Sum(f => LogCall.Matches(File.ReadAllText(f)).Count);
        Assert.True(found >= 8, $"expected the face lane's log calls, found {found}");
        Assert.NotEmpty(Violations("logger.LogWarning(ex, \"photo.orphan {Path}\", row.Path);"));
        Assert.NotEmpty(Violations("logger.LogInformation(\"face {Url}\", signedUrl);"));
        Assert.NotEmpty(Violations("_logger.LogError(\"x {Lat}\", lat);"));
        Assert.NotEmpty(Violations("logger.LogError(\"x\", check.Embedding);"));
        Assert.Empty(Violations("logger.LogWarning(ex, \"face.deletion.retry {Id}\", row.Id);"));
        Assert.Empty(Violations("logger.LogInformation(\"face.expired {Count}\", total);"));
    }

    [Fact]
    public void Face_files_never_use_the_main_photo_orphan_template_or_write_to_the_console()
    {
        foreach (var file in FaceFiles())
        {
            var src = File.ReadAllText(file);
            Assert.DoesNotContain("PhotoCleanupLog", src);
            Assert.DoesNotContain("Console.Write", src);
        }
    }
}
