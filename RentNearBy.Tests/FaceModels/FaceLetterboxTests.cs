using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Tests.FaceModels;

public class FaceLetterboxTests
{
    private static FaceImage Solid(int w, int h, byte value = 200)
    {
        var rgb = new byte[w * h * 3];
        Array.Fill(rgb, value);
        return new FaceImage(w, h, rgb);
    }

    private static byte Red(FaceImage image, int x, int y) => image.Rgb[(y * image.Width + x) * 3];

    private static DetectedFace InputFace() => new(10, 4, 20, 16, 0.9f,
        [new(12, 6), new(20, 6), new(16, 10), new(13, 14), new(19, 15)]);

    private static void AssertFace(DetectedFace f, float factor)
    {
        Assert.Equal((10 * factor, 4 * factor, 20 * factor, 16 * factor), (f.X, f.Y, f.Width, f.Height));
        Assert.Equal(0.9f, f.Score);
        Assert.Equal(InputFace().Landmarks.Select(p => new FacePoint(p.X * factor, p.Y * factor)).ToArray(), f.Landmarks.ToArray());
    }

    [Fact]
    public void Landscape_KeepsAspectAndPadsTheBottom()
    {
        var box = FaceLetterbox.Fit(Solid(128, 64), 64);
        Assert.Equal(0.5f, box.Scale);
        Assert.Equal((64, 64), (box.Input.Width, box.Input.Height));
        Assert.Equal(200, Red(box.Input, 0, 0));
        Assert.Equal(200, Red(box.Input, 63, 31));
        Assert.Equal(0, Red(box.Input, 0, 32));
        Assert.Equal(0, Red(box.Input, 63, 63));
    }

    [Fact]
    public void Portrait_UpscalesAndPadsTheRight()
    {
        var box = FaceLetterbox.Fit(Solid(48, 64), 128);
        Assert.Equal(2f, box.Scale);
        Assert.Equal(200, Red(box.Input, 95, 127));
        Assert.Equal(0, Red(box.Input, 96, 0));
        Assert.Equal(0, Red(box.Input, 127, 127));
    }

    [Fact]
    public void RoundedContentSize_DoesNotChangeTheScale()
    {
        var box = FaceLetterbox.Fit(Solid(100, 33), 64);   // content 64 x 21.12
        Assert.Equal(0.64f, box.Scale);
        Assert.Equal(200, Red(box.Input, 0, 20));
        Assert.Equal(0, Red(box.Input, 0, 21));
        var f = box.ToSource(new DetectedFace(6.4f, 6.4f, 12.8f, 12.8f, 1f, [new(3.2f, 16f)]));
        Assert.Equal(10f, f.X, 3);
        Assert.Equal(10f, f.Y, 3);
        Assert.Equal(20f, f.Width, 3);
        Assert.Equal(20f, f.Height, 3);
        Assert.Equal(5f, f.Landmarks[0].X, 3);
        Assert.Equal(25f, f.Landmarks[0].Y, 3);
    }

    [Fact]
    public void Detect_FoundAtFullScale_RunsOnceAndMapsBack()
    {
        var runs = 0;
        var faces = FaceLetterbox.Detect(Solid(128, 64), 64, 0.5f, _ => { runs++; return [InputFace()]; });
        Assert.Equal(1, runs);
        AssertFace(Assert.Single(faces), 2f);
    }

    [Fact]
    public void Detect_NothingAtFullScale_RetriesAtHalfAndMapsWithThatScale()
    {
        var inputs = new List<FaceImage>();
        var faces = FaceLetterbox.Detect(Solid(128, 64), 64, 0.5f, input =>
        {
            inputs.Add(input);
            return inputs.Count == 1 ? [] : [InputFace()];
        });
        Assert.Equal(2, inputs.Count);
        Assert.Equal((64, 64), (inputs[1].Width, inputs[1].Height));
        Assert.Equal(200, Red(inputs[1], 31, 15));
        Assert.Equal(0, Red(inputs[1], 32, 0));
        Assert.Equal(0, Red(inputs[1], 0, 16));
        AssertFace(Assert.Single(faces), 4f);
    }

    [Fact]
    public void Detect_NothingAtEitherScale_StopsAfterTwoRuns()
    {
        var runs = 0;
        Assert.Empty(FaceLetterbox.Detect(Solid(128, 64), 64, 0.5f, _ => { runs++; return []; }));
        Assert.Equal(2, runs);
    }

    [Fact]
    public void Detect_ShrinkOne_HasNoSecondRun()
    {
        var runs = 0;
        Assert.Empty(FaceLetterbox.Detect(Solid(128, 64), 64, 1f, _ => { runs++; return []; }));
        Assert.Equal(1, runs);
    }

    [Fact]
    public void The_two_chosen_values_are_range_checked()
    {
        Assert.NotEmpty(RentNearBy.Infrastructure.Services.FaceModels.FaceModelOptionsRules.Problems(
            new RentNearBy.Infrastructure.Services.FaceModels.FaceModelOptions { DetectRetryShrink = 0f }, "Production"));
        Assert.NotEmpty(RentNearBy.Core.Models.Face.FaceStageRules.Problems(new RentNearBy.Core.Models.Face.FaceStageOptions { ProfileFaceMinWidthRatio = 1.5f }));
    }
}
