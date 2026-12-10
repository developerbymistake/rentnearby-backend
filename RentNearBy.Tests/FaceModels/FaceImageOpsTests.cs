using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Tests.FaceModels;

public class FaceImageOpsTests
{
    private static FaceImage Gradient(int w, int h)
    {
        var px = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 3;
                px[o] = (byte)(x * 255 / Math.Max(1, w - 1));
                px[o + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                px[o + 2] = 40;
            }
        return new FaceImage(w, h, px);
    }

    [Fact]
    public void ImageRefusesWrongBufferSize() => Assert.Throws<ArgumentException>(() => new FaceImage(2, 2, new byte[5]));

    [Fact]
    public void Resize_ToSameSize_KeepsPixels()
    {
        var g = Gradient(8, 6);
        Assert.Equal(g.Rgb, FaceImageOps.ResizeBilinear(g, 8, 6).Rgb);
    }

    [Fact]
    public void ToChw_OrdersChannelsAsAsked()
    {
        var img = new FaceImage(1, 2, [1, 2, 3, 4, 5, 6]);
        Assert.Equal([1f, 4f, 2f, 5f, 3f, 6f], FaceImageOps.ToChw(img, bgr: false));
        Assert.Equal([3f, 6f, 2f, 5f, 1f, 4f], FaceImageOps.ToChw(img, bgr: true));
    }

    [Fact]
    public void ScaledBox_StaysInsideThePictureAndKeepsItsSizeWhenShifted()
    {
        var face = new DetectedFace(0, 0, 40, 40, 1f, []);
        var (l, t, r, b) = FaceImageOps.ScaledBox(200, 100, face, 2.7f);
        Assert.True(l >= 0 && t >= 0 && r <= 199 && b <= 99);
        Assert.Equal(0, l);
        Assert.InRange(r - l, 95, 110);
        // Scale is limited by the picture, never past its edge.
        var big = new DetectedFace(10, 10, 90, 80, 1f, []);
        var (l2, t2, r2, b2) = FaceImageOps.ScaledBox(100, 100, big, 4f);
        Assert.True(l2 >= 0 && t2 >= 0 && r2 <= 99 && b2 <= 99);
    }

    [Fact]
    public void FitSimilarity_RecoversAKnownScaleRotationShift()
    {
        var to = FaceImageOps.AlignTemplate112;
        const float s = 1.8f, ang = 0.3f, tx = 25f, ty = -7f;
        var (ca, sa) = (MathF.Cos(ang) * s, MathF.Sin(ang) * s);
        // Build source points so that template = M * source: source = M^-1 * (template - t).
        var from = to.Select(p => { var dx = p.X - tx; var dy = p.Y - ty; var d = ca * ca + sa * sa; return new FacePoint((ca * dx + sa * dy) / d, (-sa * dx + ca * dy) / d); }).ToArray();
        var (a, b, ttx, tty) = FaceImageOps.FitSimilarity(from, to);
        Assert.Equal(ca, a, 3);
        Assert.Equal(sa, b, 3);
        Assert.Equal(tx, ttx, 2);
        Assert.Equal(ty, tty, 2);
    }

    [Fact]
    public void Align112_OfAnImageAlreadyOnTheTemplate_IsIdentityLike()
    {
        var img = Gradient(112, 112);
        var aligned = FaceImageOps.Align112(img, FaceImageOps.AlignTemplate112);
        Assert.Equal(112, aligned.Width);
        for (var i = 0; i < img.Rgb.Length; i += 97) Assert.InRange(Math.Abs(img.Rgb[i] - aligned.Rgb[i]), 0, 1);
    }

    [Fact]
    public void Align112_OutsideThePicture_RepeatsTheEdge_OrIsBlackWhenAsked()
    {
        var rgb = new byte[20 * 20 * 3];
        Array.Fill(rgb, (byte)200);
        var img = new FaceImage(20, 20, rgb);
        Assert.Equal(200, FaceImageOps.Align112(img, FaceImageOps.AlignTemplate112).Rgb[^1]);
        var black = FaceImageOps.Align112(img, FaceImageOps.AlignTemplate112, zeroOutside: true);
        Assert.Equal(0, black.Rgb[^1]);
        Assert.Equal(200, black.Rgb[(5 * 112 + 5) * 3]);
    }

    [Fact]
    public void Align112_RefusesDegeneratePoints() =>
        Assert.Throws<ArgumentException>(() => FaceImageOps.Align112(Gradient(20, 20), Enumerable.Repeat(new FacePoint(5, 5), 5).ToArray()));

    [Fact]
    public void Cosine_AndNormalize_Behave()
    {
        var a = FaceImageOps.L2Normalize([3f, 4f]);
        Assert.Equal(1f, a[0] * a[0] + a[1] * a[1], 4);
        Assert.Equal(1f, FaceImageOps.Cosine([1f, 2f], [2f, 4f]), 4);
        Assert.Equal(0f, FaceImageOps.Cosine([1f, 0f], [0f, 1f]), 4);
        Assert.Equal(0f, FaceImageOps.Cosine([0f, 0f], [1f, 1f]));
        Assert.Throws<ArgumentException>(() => FaceImageOps.Cosine([1f], [1f, 2f]));
    }
}
