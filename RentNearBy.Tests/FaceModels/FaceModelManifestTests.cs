using System.Security.Cryptography;
using System.Text;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceModels;

namespace RentNearBy.Tests.FaceModels;

// BE-20: models.json rules, the version string recorded on rows, and the load refusals (no model file is needed).
public class FaceModelManifestTests
{
    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static string Json(string detectorSha, string spoofFile = "spoof.onnx") => $$"""
        {"version":"face-2026-12-a","models":[
         {"role":"detector","name":"yunet","version":"2023mar","file":"yunet.onnx","sha256":"{{detectorSha}}","inputSize":640},
         {"role":"embedder","name":"sface","version":"2021dec","file":"sface.onnx","sha256":"{{Sha("e")}}","inputSize":112},
         {"role":"spoof","name":"minifasnet-v2","version":"1","file":{{System.Text.Json.JsonSerializer.Serialize(spoofFile)}},"sha256":"{{Sha("s")}}","inputSize":80,"scale":2.7}]}
        """;

    [Fact]
    public void ValidManifest_Parses_AndVersionFitsTheColumn()
    {
        var m = FaceModelManifest.Parse(Json(Sha("d")));
        Assert.Equal(3, m.Models.Count);
        Assert.StartsWith("face-2026-12-a:", m.ModelVersion());
        Assert.True(m.ModelVersion().Length <= FaceModelManifest.VersionColumnMax);
        Assert.True(m.EmbeddingModel().Length <= FaceModelManifest.VersionColumnMax);
        Assert.StartsWith("sface-2021dec:", m.EmbeddingModel());
    }

    [Fact]
    public void ModelVersion_ChangesWhenAnyWeightsChange_AndStaysWithinColumnForLongLabels()
    {
        var a = FaceModelManifest.Parse(Json(Sha("d1"))).ModelVersion();
        var b = FaceModelManifest.Parse(Json(Sha("d2"))).ModelVersion();
        Assert.NotEqual(a, b);
        var long1 = FaceModelManifest.Parse(Json(Sha("d")));
        long1.Version = new string('v', 300);
        Assert.True(long1.ModelVersion().Length <= FaceModelManifest.VersionColumnMax);
    }

    [Theory]
    [InlineData("..\\evil.onnx")]
    [InlineData("../evil.onnx")]
    [InlineData("C:\\evil.onnx")]
    [InlineData("/etc/evil.onnx")]
    public void FileOutsideTheModelFolder_IsRefused(string file) =>
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json(Sha("d"), file)));

    [Fact]
    public void BadHashMissingRoleOrScale_AreRefused()
    {
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("abc")));
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse("""{"version":"x","models":[]}"""));
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json(Sha("d")).Replace("\"scale\":2.7", "\"scale\":0")));
    }

    [Fact]
    public void Loader_RefusesMissingDirManifestOrAlteredFile_WithoutOpeningAnything()
    {
        var opts = new FaceModelOptions();
        Assert.Throws<FaceModelException>(() => FaceModelLoader.Load("", 1, opts));
        var dir = Directory.CreateTempSubdirectory("facemodels").FullName;
        try
        {
            Assert.Throws<FaceModelException>(() => FaceModelLoader.Load(dir, 1, opts));
            File.WriteAllText(Path.Combine(dir, "models.json"), Json(Sha("expected")));
            File.WriteAllText(Path.Combine(dir, "yunet.onnx"), "tampered");
            File.WriteAllText(Path.Combine(dir, "sface.onnx"), "e");
            File.WriteAllText(Path.Combine(dir, "spoof.onnx"), "s");
            var ex = Assert.Throws<FaceModelException>(() => FaceModelLoader.Load(dir, 1, opts));
            Assert.Contains("sha256", ex.Message);
            Assert.DoesNotContain(dir, ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FakeIsRefusedInProduction_AndThresholdsAreRangeChecked()
    {
        Assert.NotEmpty(FaceModelOptionsRules.Problems(new FaceModelOptions { UseFake = true }, "Production"));
        Assert.NotEmpty(FaceModelOptionsRules.Problems(new FaceModelOptions { UseFake = true }, null));
        Assert.Empty(FaceModelOptionsRules.Problems(new FaceModelOptions { UseFake = true }, "Staging"));
        Assert.NotEmpty(FaceModelOptionsRules.Problems(new FaceModelOptions { DetectScoreThreshold = 1f }, "Staging"));
        Assert.NotEmpty(FaceModelOptionsRules.Problems(new FaceModelOptions { FakeFailureRate = 2 }, "Staging"));
    }
}
