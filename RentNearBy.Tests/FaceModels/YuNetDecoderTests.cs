using RentNearBy.Core.Models.Face.Inference;
using RentNearBy.Infrastructure.Services.FaceModels;

namespace RentNearBy.Tests.FaceModels;

public class YuNetDecoderTests
{
    private const int Size = 64;

    private static List<YuNetDecoder.Head> EmptyHeads() => YuNetDecoder.Strides.Select(s =>
    {
        var n = (Size / s) * (Size / s);
        return new YuNetDecoder.Head(new float[n], new float[n], new float[n * 4], new float[n * 10]);
    }).ToList();

    [Fact]
    public void OneHotCell_DecodesBoxAndLandmarks()
    {
        var heads = EmptyHeads();
        var h = heads[0];                       // stride 8, 8x8 cells
        const int r = 2, c = 3, i = r * 8 + c;
        h.Cls[i] = 0.9f; h.Obj[i] = 0.9f;
        h.Bbox[i * 4] = 0.5f; h.Bbox[i * 4 + 1] = 0.5f; h.Bbox[i * 4 + 2] = MathF.Log(2f); h.Bbox[i * 4 + 3] = MathF.Log(3f);
        for (var n = 0; n < 5; n++) { h.Kps[i * 10 + 2 * n] = n; h.Kps[i * 10 + 2 * n + 1] = -n; }
        var faces = YuNetDecoder.Decode(heads, Size, 0.7f, 0.3f, 5);
        var f = Assert.Single(faces);
        Assert.Equal(0.9f, f.Score, 3);
        Assert.Equal((3.5f * 8) - 8f, f.X, 3);      // cx - w/2 with w = 2*8
        Assert.Equal((2.5f * 8) - 12f, f.Y, 3);     // cy - h/2 with h = 3*8
        Assert.Equal(16f, f.Width, 3);
        Assert.Equal(24f, f.Height, 3);
        Assert.Equal(5, f.Landmarks.Count);
        Assert.Equal((3 + 2) * 8f, f.Landmarks[2].X, 3);
        Assert.Equal((2 - 2) * 8f, f.Landmarks[2].Y, 3);
    }

    [Fact]
    public void BelowThreshold_GivesNothing()
    {
        var heads = EmptyHeads();
        heads[1].Cls[0] = 0.4f; heads[1].Obj[0] = 0.4f;
        Assert.Empty(YuNetDecoder.Decode(heads, Size, 0.7f, 0.3f, 5));
    }

    [Fact]
    public void Nms_KeepsTheBestOfOverlappingAndRespectsMax()
    {
        var a = new DetectedFace(0, 0, 10, 10, 0.9f, []);
        var b = new DetectedFace(1, 1, 10, 10, 0.8f, []);
        var far = new DetectedFace(50, 50, 10, 10, 0.7f, []);
        var kept = YuNetDecoder.Nms([b, far, a], 0.3f, 5);
        Assert.Equal([0.9f, 0.7f], kept.Select(f => f.Score).ToArray());
        Assert.Single(YuNetDecoder.Nms([b, far, a], 0.3f, 1));
    }

    [Fact]
    public void ShortOutput_ThrowsModelException()
    {
        var heads = EmptyHeads();
        heads[2] = new YuNetDecoder.Head([], [], [], []);
        Assert.Throws<FaceModelException>(() => YuNetDecoder.Decode(heads, Size, 0.7f, 0.3f, 5));
    }

    [Fact]
    public void ToSource_ScalesBoxAndPoints()
    {
        var f = YuNetDecoder.ToSource(new DetectedFace(10, 20, 30, 40, 1f, [new FacePoint(5, 5)]), 2f, 3f);
        Assert.Equal((20f, 60f, 60f, 120f), (f.X, f.Y, f.Width, f.Height));
        Assert.Equal(new FacePoint(10, 15), f.Landmarks[0]);
    }

    [Fact]
    public void SpoofSoftmax_ReadsClassOneAsReal()
    {
        Assert.Equal(1f, OnnxSpoofClassifier.RealProbability([0f, 50f, 0f]), 3);
        Assert.Equal(0f, OnnxSpoofClassifier.RealProbability([50f, 0f, 0f]), 3);
        Assert.Equal(1f / 3f, OnnxSpoofClassifier.RealProbability([1f, 1f, 1f]), 4);
        Assert.Throws<FaceModelException>(() => OnnxSpoofClassifier.RealProbability([1f]));
    }
}
