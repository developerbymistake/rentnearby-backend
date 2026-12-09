using System.Text.RegularExpressions;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.FaceApi;

public class FaceApiGuardTests
{
    private static string Root => CompletionCounterGuardTests.Root();
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    [Fact]
    public void FramesRoute_IsSeekerOnly_CappedBeforeBinding_AndWithoutAntiforgery()
    {
        var line = Src("RentNearBy.Api", "Endpoints", "FaceEndpoints.cs").Split('\n').Single(l => l.Contains("FaceHandlers.SubmitFrames"));
        Assert.Contains(".SeekerOnly()", line);
        Assert.Contains(".DisableAntiforgery()", line);
        Assert.Contains(".FaceFramesBodyLimited()", line);
        Assert.Contains("MaxRequestBytes", Src("RentNearBy.Api", "Filters", "FaceBodyLimit.cs"));
    }

    [Fact]
    public void EveryFaceRoute_IsSeekerOnly()
    {
        var lines = Src("RentNearBy.Api", "Endpoints", "FaceEndpoints.cs").Split('\n').Where(l => l.Contains("group.Map")).ToList();
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Contains(".SeekerOnly()", l));
    }

    [Fact]
    public void FramesHandler_ChecksTheShapeBeforeItReadsAnyFileIntoMemory()
    {
        var src = Src("RentNearBy.Api", "Handlers", "Face", "FaceHandlers.cs");
        var cap = src.IndexOf("files.Count <= o.FrameMax && files.Sum(f => f.Length) <= o.FrameMaxBytes", StringComparison.Ordinal);
        var read = src.IndexOf("CopyToAsync", StringComparison.Ordinal);
        Assert.True(cap > 0 && read > cap);
        Assert.Contains("TryParseKey", src);
    }

    [Fact]
    public void ServiceChecksJpegAndHeaderBeforeAnyUpload_AndTheClaimBeforeAndTheNonceAfterTheUpload()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "FaceApi", "FaceService.cs");
        var frameOk = src.IndexOf("FaceRules.FrameOk(", StringComparison.Ordinal);
        var upload = src.IndexOf("photos.Value.SaveFrameAsync(", StringComparison.Ordinal);
        var consume = src.IndexOf("sessions.ConsumeNonceAsync(", StringComparison.Ordinal);
        var insert = src.IndexOf("checks.InsertQueuedAsync(", StringComparison.Ordinal);
        var claim = src.IndexOf("sessions.TryClaimAsync(", StringComparison.Ordinal);
        Assert.True(frameOk > 0 && claim > frameOk && upload > claim && consume > upload && insert > consume);
        Assert.True(src.IndexOf("checks.FindByKeyAsync(me, FaceRules.KeyOf(", StringComparison.Ordinal) < src.IndexOf("sessions.GetSessionAsync(", StringComparison.Ordinal));
        var handler = Src("RentNearBy.Api", "Handlers", "Face", "FaceHandlers.cs");
        Assert.True(handler.IndexOf("face.PrecheckAsync(", StringComparison.Ordinal) < handler.IndexOf("request.ReadFormAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void FaceApiCode_NeverLogsASecret()
    {
        string[] files =
        [
            Path.Combine("RentNearBy.Infrastructure", "Services", "FaceApi", "FaceService.cs"),
            Path.Combine("RentNearBy.Infrastructure", "Services", "FaceApi", "FaceFlagReader.cs"),
            Path.Combine("RentNearBy.Infrastructure", "Services", "FaceApi", "FaceQueueDepth.cs"),
            Path.Combine("RentNearBy.Api", "Handlers", "Face", "FaceHandlers.cs"),
        ];
        // The event name is text; only the placeholders carry data, and they may only be a type name, a short reason label, a flag key or a count.
        string[] allowed = ["Kind", "Reason", "Flag", "Count"];
        var seen = 0;
        foreach (var file in files)
            foreach (var call in Regex.Matches(Src(file), "logger\\.Log\\w+\\(([^;]*);").Cast<Match>())
            {
                seen++;
                var template = Regex.Match(call.Groups[1].Value, "\"([^\"]*)\"").Groups[1].Value;
                Assert.All(Regex.Matches(template, @"\{(\w+)\}").Select(m => m.Groups[1].Value), name => Assert.Contains(name, allowed));
                // The service logs the exception TYPE only, never the message or the exception itself (it can hold a path or a URL).
                if (file.EndsWith("FaceService.cs", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain("ex.Message", call.Value);
                    Assert.DoesNotMatch(@"\(ex\s*,", call.Value);
                }
            }
        Assert.True(seen >= 6);
    }

    [Fact]
    public void FaceApiSources_HoldNoHardCodedThresholds()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "FaceApi", "FaceService.cs");
        Assert.DoesNotMatch(@"(MaxAttempts|max)\s*[:=]\s*\d", src);
        Assert.Contains("O.TriesPerDay", src);
        Assert.Contains("O.QueueMax", src);
    }
}
