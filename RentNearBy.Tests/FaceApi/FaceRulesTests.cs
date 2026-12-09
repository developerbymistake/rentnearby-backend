using RentNearBy.Core.Models.Face;

namespace RentNearBy.Tests.FaceApi;

// BE-13/14/41/42: the pure checks of the frames request. No decode, no network.
public class FaceRulesTests
{
    private static readonly FaceOptions O = new();

    // SOI, an APP1 segment (EXIF-like filler), then SOF0 with the given size.
    internal static byte[] Jpeg(int width = 480, int height = 480, int app1 = 40, byte sof = 0xC0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xE1, (byte)((app1 + 2) >> 8), (byte)((app1 + 2) & 0xFF)]);
        bytes.AddRange(new byte[app1]);
        bytes.AddRange([0xFF, sof, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)(height & 0xFF), (byte)(width >> 8), (byte)(width & 0xFF), 0x03]);
        bytes.AddRange(new byte[9]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]);
        return [.. bytes];
    }

    [Theory]
    [InlineData(480, 640, 0xC0)]
    [InlineData(300, 300, 0xC2)]
    [InlineData(1024, 768, 0xC1)]
    public void JpegSize_ReadsTheHeaderOnly(int w, int h, byte sof)
    {
        Assert.True(FaceRules.TryJpegSize(Jpeg(w, h, sof: sof), out var width, out var height));
        Assert.Equal((w, h), (width, height));
    }

    [Fact]
    public void JpegSize_RefusesNonJpegAndTruncated()
    {
        Assert.False(FaceRules.TryJpegSize("GIF89a-not-a-jpeg"u8, out _, out _));
        Assert.False(FaceRules.TryJpegSize(new byte[] { 0xFF, 0xD8, 0xFF }, out _, out _));
        Assert.False(FaceRules.TryJpegSize(Jpeg()[..12], out _, out _));
        Assert.False(FaceRules.TryJpegSize(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x00 }, out _, out _));
    }

    [Fact]
    public void FrameOk_RefusesPngWebpTinyHugeAndHeaderless()
    {
        Assert.True(FaceRules.FrameOk(Jpeg(), O, out _));
        Assert.False(FaceRules.FrameOk([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0], O, out var magic));
        Assert.Equal("magic", magic);
        Assert.False(FaceRules.FrameOk(Jpeg(100, 100), O, out var small));
        Assert.Equal("small", small);
        Assert.False(FaceRules.FrameOk(Jpeg(5000, 4000), O, out var large));
        Assert.Equal("large", large);
        Assert.False(FaceRules.FrameOk([0xFF, 0xD8, 0xFF, 0xD9], O, out var header));
        Assert.Equal("header", header);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(5, true)]
    [InlineData(2, false)]
    [InlineData(6, false)]
    public void FramesShape_CountRange(int count, bool ok)
        => Assert.Equal(ok, FaceRules.FramesShapeOk(Enumerable.Repeat(100_000L, count).ToList(), O));

    [Fact]
    public void FramesShape_TotalCapAndEmptyFrame()
    {
        Assert.False(FaceRules.FramesShapeOk([600_000, 600_000, 10], O));
        Assert.True(FaceRules.FramesShapeOk([300_000, 300_000, 300_000], O));
        Assert.False(FaceRules.FramesShapeOk([100, 0, 100], O));
    }

    [Theory]
    [InlineData(30.3, 78.0, 40.0, true)]
    [InlineData(-90.0, 180.0, 5000.0, true)]
    [InlineData(0.0, 0.0, 10.0, false)]
    [InlineData(91.0, 10.0, 10.0, false)]
    [InlineData(10.0, 181.0, 10.0, false)]
    [InlineData(30.3, 78.0, 0.0, false)]
    [InlineData(30.3, 78.0, 5001.0, false)]
    [InlineData(double.NaN, 78.0, 10.0, false)]
    public void Location_Sanity(double lat, double lon, double accuracy, bool ok)
        => Assert.Equal(ok, FaceRules.LocationOk(lat, lon, accuracy, O));

    [Fact]
    public void Location_MissingParts_AreRefused()
    {
        Assert.False(FaceRules.LocationOk(null, 78, 10, O));
        Assert.False(FaceRules.LocationOk(30, null, 10, O));
        Assert.False(FaceRules.LocationOk(30, 78, null, O));
    }

    [Fact]
    public void Round_IsAboutOneKilometre()
    {
        Assert.Equal(30.31f, FaceRules.Round(30.3149));
        Assert.Equal(78.03f, FaceRules.Round(78.0251));
    }

    [Fact]
    public void ChooseSteps_TwoDistinctStepsFromTheCatalog_InTheOrderTheSourceGives()
    {
        var steps = FaceRules.ChooseSteps(n => n - 1);
        Assert.Equal(2, steps.Length);
        Assert.Equal(2, steps.Distinct().Count());
        Assert.All(steps, s => Assert.Contains(s, FaceRules.StepCatalog));
        Assert.Equal(["turn_right", "turn_left"], steps);
        Assert.Equal(["blink", "turn_left"], FaceRules.ChooseSteps(_ => 0));
    }

    [Fact]
    public void ChooseSteps_RealRandomness_ProducesMoreThanOneOrder()
    {
        var seen = Enumerable.Range(0, 200).Select(_ => string.Join(',', FaceRules.ChooseSteps(System.Security.Cryptography.RandomNumberGenerator.GetInt32))).Distinct().Count();
        Assert.True(seen > 1);
        Assert.True(string.Join(',', FaceRules.StepCatalog.Select(s => s)).Length <= 40);
    }

    [Fact]
    public void Nonce_IsRandom_AndComparedInConstantTimeForm()
    {
        var a = FaceRules.NewNonce();
        Assert.NotEqual(a, FaceRules.NewNonce());
        Assert.True(a.Length >= 30);
        Assert.DoesNotContain('=', a);
        Assert.True(FaceRules.NonceEquals(a, a));
        Assert.False(FaceRules.NonceEquals(a, a + "x"));
        Assert.False(FaceRules.NonceEquals(a, null));
        Assert.False(FaceRules.NonceEquals(null, null));
    }

    [Fact]
    public void IntegrityNonce_BindsNonceUserAndSession()
    {
        var u = Guid.NewGuid();
        var s = Guid.NewGuid();
        var one = FaceRules.IntegrityNonce("n", u, s);
        Assert.Equal(one, FaceRules.IntegrityNonce("n", u, s));
        Assert.NotEqual(one, FaceRules.IntegrityNonce("m", u, s));
        Assert.NotEqual(one, FaceRules.IntegrityNonce("n", Guid.NewGuid(), s));
        Assert.NotEqual(one, FaceRules.IntegrityNonce("n", u, Guid.NewGuid()));
    }

    [Fact]
    public void IntegrityRequestHash_BindsTheSeedToTheFrames()
    {
        byte[][] a = [[1, 2, 3], [4, 5]];
        byte[][] b = [[1, 2, 3], [4, 6]];
        var hash = FaceRules.FrameBundleHash(a);
        Assert.Equal(hash, FaceRules.FrameBundleHash(a));
        Assert.NotEqual(hash, FaceRules.FrameBundleHash(b));
        var one = FaceRules.IntegrityRequestHash("seed", hash);
        Assert.Equal(one, FaceRules.IntegrityRequestHash("seed", hash));
        Assert.NotEqual(one, FaceRules.IntegrityRequestHash("seed", FaceRules.FrameBundleHash(b)));
        Assert.NotEqual(one, FaceRules.IntegrityRequestHash("other", hash));
    }

    [Fact]
    public void DeviceHash_NeverKeepsTheId_AndNeedsAnId()
    {
        var h = FaceRules.DeviceHash("android-id-123", "salt");
        Assert.Equal(64, h!.Length);
        Assert.DoesNotContain("android", h);
        Assert.Equal(h, FaceRules.DeviceHash(" android-id-123 ", "salt"));
        Assert.NotEqual(h, FaceRules.DeviceHash("android-id-123", "salt2"));
        Assert.Null(FaceRules.DeviceHash("", "salt"));
        Assert.Null(FaceRules.DeviceHash(null, "salt"));
        Assert.Null(FaceRules.DeviceHash(new string('x', 201), "salt"));
    }

    [Fact]
    public void IdempotencyKey_IsSessionPlusAttempt()
    {
        var id = Guid.NewGuid();
        Assert.True(FaceRules.TryParseKey(FaceRules.KeyOf(id, 2), out var session, out var attempt));
        Assert.Equal((id, 2), (session, attempt));
        Assert.False(FaceRules.TryParseKey(null, out _, out _));
        Assert.False(FaceRules.TryParseKey("", out _, out _));
        Assert.False(FaceRules.TryParseKey(id.ToString(), out _, out _));
        Assert.False(FaceRules.TryParseKey($"{id}:0", out _, out _));
        Assert.False(FaceRules.TryParseKey($"{id}:10", out _, out _));
        Assert.False(FaceRules.TryParseKey($"not-a-guid:1", out _, out _));
        Assert.False(FaceRules.TryParseKey(new string('a', 81), out _, out _));
        Assert.True(FaceRules.KeyOf(id, 9).Length <= 80);
    }
}
