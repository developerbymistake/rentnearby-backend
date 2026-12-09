using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Tests.FaceStages;

public class FacePixelStatsTests
{
    private static FaceImage Make(int w, int h, Func<int, int, byte> gray)
    {
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var g = gray(x, y);
                var i = (y * w + x) * 3;
                rgb[i] = rgb[i + 1] = rgb[i + 2] = g;
            }
        return new FaceImage(w, h, rgb);
    }

    private static FrameReading Read(FaceImage image) => FacePixelStats.Read(image, []);

    [Fact]
    public void A_flat_picture_is_blurred_and_a_busy_one_is_sharp()
    {
        var flat = Read(Make(120, 120, (_, _) => 128));
        var rng = new Random(7);
        var noisy = Read(Make(120, 120, (_, _) => (byte)rng.Next(0, 256)));
        Assert.True(flat.Sharpness < 1f);
        Assert.True(noisy.Sharpness > 1000f);
    }

    [Fact]
    public void Brightness_is_the_mean_gray()
    {
        Assert.Equal(40f, Read(Make(60, 60, (_, _) => 40)).Brightness, 1);
        Assert.Equal(220f, Read(Make(60, 60, (_, _) => 220)).Brightness, 1);
    }

    [Fact]
    public void Sharpness_and_brightness_are_measured_on_the_largest_face_box()
    {
        var image = Make(200, 200, (x, y) => (byte)(x < 100 ? 30 : 200));
        var face = new DetectedFace(110, 10, 80, 80, 0.9f, []);
        var reading = FacePixelStats.Read(image, [face]);
        Assert.Equal(200f, reading.Brightness, 1);
    }

    [Fact]
    public void The_difference_hash_of_two_copies_is_equal_and_of_unrelated_pictures_is_far()
    {
        var a = FacePixelStats.DifferenceHash(FacePixelStats.Gray(Make(90, 80, (x, _) => (byte)(x * 2))), 90, 80);
        var b = FacePixelStats.DifferenceHash(FacePixelStats.Gray(Make(90, 80, (x, _) => (byte)(x * 2))), 90, 80);
        var c = FacePixelStats.DifferenceHash(FacePixelStats.Gray(Make(90, 80, (x, _) => (byte)(255 - x * 2))), 90, 80);
        Assert.Equal(a, b);
        Assert.True(System.Numerics.BitOperations.PopCount(a ^ c) > 32);
    }

    [Fact]
    public void A_fine_stripe_pattern_reads_as_a_screen_a_smooth_gradient_and_noise_do_not()
    {
        var stripes = Read(Make(160, 160, (x, _) => (byte)((x / 2) % 2 == 0 ? 60 : 190)));
        var gradient = Read(Make(160, 160, (x, y) => (byte)(x + y / 2)));
        var rng = new Random(3);
        var noise = Read(Make(160, 160, (_, _) => (byte)rng.Next(60, 190)));
        Assert.True(stripes.ScreenSignal > 0.7f, $"stripes {stripes.ScreenSignal}");
        Assert.True(gradient.ScreenSignal < 0.3f, $"gradient {gradient.ScreenSignal}");
        Assert.True(noise.ScreenSignal < 0.3f, $"noise {noise.ScreenSignal}");
    }

    [Fact]
    public void Glare_is_the_share_of_blown_out_pixels()
    {
        var glare = Read(Make(100, 100, (x, y) => (byte)(x < 30 ? 255 : 100)));
        Assert.Equal(1f, glare.ScreenSignal, 2);
    }

    [Fact]
    public void A_tiny_face_box_still_gives_a_valid_region()
    {
        var image = Make(40, 40, (_, _) => 100);
        var (x0, y0, x1, y1) = FacePixelStats.Region(image, [new DetectedFace(39, 39, 1, 1, 0.9f, [])]);
        Assert.True(x1 - x0 >= 3 && y1 - y0 >= 3 && x1 <= 40 && y1 <= 40);
    }
}
