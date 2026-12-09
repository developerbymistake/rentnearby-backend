using System.Diagnostics;
using RentNearBy.Core.Models.Face.Inference;
using RentNearBy.Infrastructure.Services.FaceModels;

namespace RentNearBy.Tests.FaceModels;

// BE-20: the fake behind the model interfaces (tests and load runs).
public class FakeFaceModelsTests
{
    private static FaceImage Flat(byte v, int w = 64, int h = 64) => new(w, h, Enumerable.Repeat(v, w * h * 3).ToArray());

    private static FaceImage Pattern(int seed)
    {
        var px = new byte[64 * 64 * 3];
        for (var i = 0; i < px.Length; i++) px[i] = (byte)(((i / 3 % 64) * (seed + 1) + (i / 3 / 64) * 3) % 256);
        return new FaceImage(64, 64, px);
    }

    [Fact]
    public void ImplementsAllThreeSeams_AndReportsItsVersion()
    {
        var set = new FakeFaceModels().AsSet();
        var img = Flat(100);
        var face = Assert.Single(set.Detector.Detect(img));
        Assert.Equal(5, face.Landmarks.Count);
        Assert.Equal(0.95f, set.Spoof.Score(img, face).Live);
        Assert.Equal(128, set.Embedder.Embed(img, face).Length);
        Assert.Equal(3, set.Models.Count);
        Assert.True(set.ModelVersion.Length <= 96);
    }

    [Fact]
    public void SamePictureGivesSameVector_DifferentPicturesDiffer()
    {
        var f = new FakeFaceModels();
        var a = Pattern(1);
        var face = f.Detect(a)[0];
        var v1 = f.Embed(a, face);
        Assert.Equal(1f, FaceImageOps.Cosine(v1, f.Embed(Pattern(1), face)), 4);
        Assert.True(FaceImageOps.Cosine(v1, f.Embed(Pattern(7), face)) < 0.95f);
    }

    [Fact]
    public void FailureRateOne_AlwaysThrows_ZeroNever()
    {
        var img = Flat(10);
        var always = new FakeFaceModels(failureRate: 1);
        Assert.Throws<FaceModelException>(() => always.Detect(img));
        var never = new FakeFaceModels(failureRate: 0);
        for (var i = 0; i < 50; i++) never.Detect(img);
        Assert.Equal(50, never.Calls);
    }

    [Fact]
    public void FailureRate_UsesTheInjectedRandom()
    {
        var rolls = new Queue<double>([0.9, 0.1, 0.9]);
        var f = new FakeFaceModels(failureRate: 0.5, random: rolls.Dequeue);
        var img = Flat(10);
        f.Detect(img);
        Assert.Throws<FaceModelException>(() => f.Detect(img));
        f.Detect(img);
    }

    [Fact]
    public void Latency_IsApplied()
    {
        var f = new FakeFaceModels(latencyMilliseconds: 40);
        var sw = Stopwatch.StartNew();
        f.Detect(Flat(1));
        Assert.True(sw.ElapsedMilliseconds >= 35);
    }

    [Fact]
    public void ConcurrentCalls_AreSafe()
    {
        var f = new FakeFaceModels();
        var img = Pattern(2);
        Parallel.For(0, 200, _ => { var face = f.Detect(img)[0]; f.Embed(img, face); });
        Assert.Equal(400, f.Calls);
    }
}
