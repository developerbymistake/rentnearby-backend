using System.Security.Cryptography;
using System.Text;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;
using RentNearBy.Infrastructure.Services.FaceModels;

namespace RentNearBy.Tests.FaceModels;

// Numbers here are test values, not figures of any model.
public class FaceEmbedderSwapTests
{
    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private const string Fields = ",\"inputMean\":10,\"inputStd\":2,\"matchThreshold\":0.11,\"duplicateThreshold\":0.22";

    private static string Json(string name, string extra, int inputSize = 112) => $$"""
        {"version":"t","models":[
         {"role":"detector","name":"d","version":"1","file":"d.onnx","sha256":"{{Sha("d")}}","inputSize":320},
         {"role":"embedder","name":"{{name}}","version":"1","file":"e.onnx","sha256":"{{Sha("e")}}","inputSize":{{inputSize}}{{extra}}},
         {"role":"spoof","name":"s","version":"1","file":"s.onnx","sha256":"{{Sha("s")}}","inputSize":80,"scale":2.7}]}
        """;

    [Fact]
    public void An_SFace_manifest_keeps_its_names_and_takes_the_options_thresholds()
    {
        var m = FaceModelManifest.Parse(Json("sface", ""));
        Assert.Equal($"sface-1:{Sha("e")[..12]}", m.EmbeddingModel());
        var all = string.Join("|", Sha("d"), Sha("e"), Sha("s"));
        Assert.Equal($"t:{Sha(all)[..12]}", m.ModelVersion());
        Assert.Equal((0.31f, 0.41f), m.Thresholds(0.31f, 0.41f));
    }

    [Theory]
    [InlineData("face_recognition_sface", "e.onnx")]
    [InlineData("recognizer", "face_recognition_sface_2021dec.onnx")]
    public void SFace_is_known_by_its_name_or_its_file(string name, string file)
        => Assert.True(FaceModelManifest.Parse(Json(name, "").Replace("e.onnx", file)).Models.Single(m => m.Role == FaceModelRoles.Embedder).IsSFace);

    [Fact]
    public void Another_embedder_uses_its_own_thresholds()
        => Assert.Equal((0.11f, 0.22f), FaceModelManifest.Parse(Json("other", Fields)).Thresholds(0.31f, 0.41f));

    [Theory]
    [InlineData("inputMean")]
    [InlineData("inputStd")]
    [InlineData("matchThreshold")]
    [InlineData("duplicateThreshold")]
    public void Another_embedder_without_one_of_its_values_is_refused(string missing)
    {
        var extra = string.Join(",", Fields.Split(',').Where(f => !f.Contains(missing)));
        Assert.Contains(missing, Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("other", extra))).Message);
    }

    [Fact]
    public void Wrong_values_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("other", Fields, inputSize: 160)));
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("other", Fields.Replace("\"inputStd\":2", "\"inputStd\":0"))));
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("other", Fields.Replace("0.22", "0.05"))));
        Assert.Throws<InvalidDataException>(() => FaceModelManifest.Parse(Json("sface", ",\"inputMean\":10")));
    }

    [Fact]
    public void Another_mean_or_std_is_another_embedding_model()
    {
        var a = FaceModelManifest.Parse(Json("other", Fields));
        var b = FaceModelManifest.Parse(Json("other", Fields.Replace("\"inputStd\":2", "\"inputStd\":3")));
        Assert.NotEqual(a.EmbeddingModel(), b.EmbeddingModel());
        Assert.False(FaceAdminRules.SameModelSet(a.ModelVersion(), b.ModelVersion()));
    }

    [Fact]
    public void A_check_of_the_old_embedder_is_not_of_the_new_model_set()
        => Assert.False(FaceAdminRules.SameModelSet(FaceModelManifest.Parse(Json("sface", "")).ModelVersion(),
            FaceModelManifest.Parse(Json("other", Fields).Replace(Sha("e"), Sha("e2"))).ModelVersion()));

    [Fact]
    public void The_input_is_RGB_planes_minus_mean_over_std()
        => Assert.Equal(new[] { 5f, 10f, 20f }, FaceEmbedders.ArcFaceInput(new FaceImage(1, 1, [20, 30, 50]), 10f, 2f));

    [Fact]
    public void The_vector_length_comes_from_the_model_file()
    {
        Assert.Equal(7, FaceEmbedders.OutputLength([-1, 7], "x"));
        Assert.Throws<FaceModelException>(() => FaceEmbedders.OutputLength([-1, -1], "x"));
        Assert.Throws<FaceModelException>(() => FaceEmbedders.CheckSFaceOutput([1, 7]));
        FaceEmbedders.CheckSFaceOutput([1, 128]);
    }

    [Fact]
    public void Longer_vectors_round_trip_and_are_never_compared_with_other_lengths()
    {
        var v = new float[512];
        v[500] = 1f;
        var bytes = FaceEmbeddings.ToBytes(v);
        Assert.Equal(v, FaceEmbeddings.FromBytes(bytes, 512));
        Assert.Null(FaceEmbeddings.FromBytes(bytes, 128));

        var index = new FaceDuplicateIndex();
        var other = Guid.NewGuid();
        index.Load([(other, "m", v)], 10);
        index.Add(Guid.NewGuid(), "m", [1f, 0f]);
        Assert.Equal(other, index.Find(v, ["m"], Guid.NewGuid(), 0.9f, TimeSpan.FromSeconds(5)).User);
        Assert.Null(index.Find([0f, 1f, 0f], ["m"], Guid.NewGuid(), 0.1f, TimeSpan.FromSeconds(5)).User);
    }

    [Fact]
    public void The_fake_set_carries_the_options_thresholds()
    {
        var set = new FakeFaceModels().AsSet(new FaceStageOptions { RejectBelowMatch = 0.31f, DuplicateAbove = 0.41f });
        Assert.Equal((0.31f, 0.41f), (set.MatchThreshold, set.DuplicateThreshold));
    }
}
