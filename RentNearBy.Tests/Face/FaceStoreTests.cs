using Microsoft.Extensions.Configuration;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FacePhotos;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace RentNearBy.Tests.Face;

// BE-17 / BE-18: the face picture store. No network: keys are fake, signing and re-encoding are local.
public class FaceStoreTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Check = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static IConfiguration Good(params (string Key, string? Value)[] extra)
        => Config([("CLOUDINARY_FACE_CLOUD_NAME", "face-cloud"), ("CLOUDINARY_FACE_API_KEY", "key"), ("CLOUDINARY_FACE_API_SECRET", "secret"),
            ("CLOUDINARY_CLOUD_NAME", "main-cloud"), .. extra]);

    [Fact]
    public void Folders_follow_the_spec()
    {
        Assert.Equal($"bakhli/user_{User}/face/{Check}/", FacePhotoPaths.FrameFolder(User, Check));
        Assert.Equal($"bakhli/user_{User}/face_approved/", FacePhotoPaths.ApprovedFolder(User));
        Assert.StartsWith(FacePhotoPaths.FrameFolder(User, Check), FacePhotoPaths.NewFrameId(User, Check));
        Assert.StartsWith(FacePhotoPaths.ApprovedFolder(User), FacePhotoPaths.NewApprovedId(User));
        Assert.Equal("authenticated", FacePhotoPaths.DeliveryType);
        Assert.Equal(60, FacePhotoPaths.SignedUrlSeconds);
    }

    [Theory]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/33333333-3333-3333-3333-333333333333/abc-1", true)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face_approved/abc-1", true)]
    [InlineData("bakhli/user_22222222-2222-2222-2222-222222222222/face/33333333-3333-3333-3333-333333333333/abc", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/profile/abc", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/quote/logo/abc", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/../profile/abc", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/a//b", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/abc?x=1", false)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_path_must_belong_to_the_user_face_folders(string? path, bool expected)
        => Assert.Equal(expected, FacePhotoPaths.Belongs(path, User));

    [Theory]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face/33333333-3333-3333-3333-333333333333/abc", true)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/face_approved/abc", true)]
    [InlineData("bakhli/user_11111111-1111-1111-1111-111111111111/listing_1/abc", false)]
    [InlineData("bakhli/banners/district_1/abc", false)]
    [InlineData("bakhli/user_not-a-guid/face/abc", false)]
    public void The_sweeper_deletes_only_face_assets(string path, bool expected)
        => Assert.Equal(expected, FacePhotoStore.IsFaceAssetPath(path));

    [Fact]
    public void Missing_keys_are_named_without_values()
    {
        var c = Config(("CLOUDINARY_FACE_CLOUD_NAME", "face-cloud"));
        Assert.Equal(["CLOUDINARY_FACE_API_KEY", "CLOUDINARY_FACE_API_SECRET"], FaceStoreConfig.MissingKeys(c));
        var ex = Assert.Throws<InvalidOperationException>(() => new FacePhotoStore(c));
        Assert.Contains("CLOUDINARY_FACE_API_KEY", ex.Message);
        Assert.DoesNotContain("face-cloud", ex.Message);
        Assert.False(FaceStoreConfig.IsConfigured(c));
    }

    [Fact]
    public void Main_account_keys_are_refused_as_face_keys()
    {
        var c = Config(("CLOUDINARY_FACE_CLOUD_NAME", "Main-Cloud"), ("CLOUDINARY_FACE_API_KEY", "k"), ("CLOUDINARY_FACE_API_SECRET", "s"), ("CLOUDINARY_CLOUD_NAME", "main-cloud"));
        Assert.True(FaceStoreConfig.SameAccountAsMain(c));
        Assert.Throws<InvalidOperationException>(() => new FacePhotoStore(c));
        Assert.False(FaceStoreConfig.SameAccountAsMain(Good()));
    }

    [Fact]
    public void Startup_check_demands_the_keys_only_when_the_face_check_is_enabled()
    {
        var off = Config();
        new FaceStoreStartupCheck(off).StartAsync(default).GetAwaiter().GetResult();
        var on = Config(("Face:Enabled", "true"));
        new FaceStoreStartupCheck(on).StartAsync(default).GetAwaiter().GetResult();
        Assert.False(FaceStoreConfig.FaceEnabled(on));
        Assert.True(FaceStoreConfig.FaceEnabled(Good()));
        Assert.False(FaceStoreConfig.FaceEnabled(Good(("Face:Enabled", "false"))));
        new FaceStoreStartupCheck(Good(("Face:Enabled", "true"))).StartAsync(default).GetAwaiter().GetResult();
    }

    [Fact]
    public void Options_have_placeholder_defaults_and_clamped_overrides()
    {
        var d = FaceStoreOptions.From(Config());
        Assert.Equal(480, d.BoxPx);
        Assert.Equal(2, d.DecodePermits);
        var o = FaceStoreOptions.From(Config(("Face:Store:BoxPx", "99999"), ("Face:Store:DecodePermits", "0"), ("Face:Store:HardMaxBytes", "x")));
        Assert.Equal(1280, o.BoxPx);
        Assert.Equal(1, o.DecodePermits);
        Assert.Equal(300 * 1024, o.HardMaxBytes);
    }

    [Fact]
    public void Signed_url_is_a_60_second_authenticated_private_download_for_the_users_own_path_only()
    {
        var store = new FacePhotoStore(Good());
        var path = FacePhotoPaths.NewFrameId(User, Check);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var url = store.SignedUrl(User, path);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        var expires = long.Parse(query["expires_at"]!);
        Assert.InRange(expires - before, 58, 62);
        Assert.Equal("authenticated", query["type"]);
        Assert.NotNull(query["signature"]);
        Assert.Contains("face-cloud", url);
        Assert.DoesNotContain("secret", url);
        Assert.Throws<ArgumentException>(() => store.SignedUrl(Other, path));
        Assert.Throws<ArgumentException>(() => store.SignedUrl(User, $"bakhli/user_{User}/profile/x"));
    }

    [Fact]
    public async Task Frames_are_re_encoded_to_the_face_box_without_metadata_and_never_touch_the_shared_gate()
    {
        var store = new FacePhotoStore(Good());
        using var big = new Image<Rgba32>(1600, 1200, new Rgba32(40, 90, 160, 255));
        using var input = new MemoryStream();
        big.SaveAsJpeg(input);
        input.Position = 0;
        var free = PhotoService.FreeDecodeSlots;
        using var output = await store.PrepareAsync(input);
        Assert.Equal(free, PhotoService.FreeDecodeSlots);
        using var image = Image.Load(output);
        Assert.Equal(480, image.Width);
        Assert.Equal(360, image.Height);
        Assert.Null(image.Metadata.ExifProfile);
        Assert.True(output.Length <= 300 * 1024);
    }

    [Fact]
    public async Task A_broken_body_is_an_invalid_photo_not_an_upload()
    {
        var store = new FacePhotoStore(Good());
        await Assert.ThrowsAsync<InvalidPhotoException>(() => store.PrepareAsync(new MemoryStream(TestImages.Garbage())));
    }

    [Fact]
    public async Task The_save_path_has_its_own_decode_gate()
    {
        var store = new FacePhotoStore(Good(("Face:Store:DecodePermits", "1"), ("Face:Store:DecodeWaitSeconds", "1")));
        var gate = (SemaphoreSlim)typeof(FacePhotoStore).GetField("_decodeGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
        await gate.WaitAsync();
        try
        {
            await Assert.ThrowsAsync<PhotoBusyException>(() => store.PrepareAsync(new MemoryStream(TestImages.PortraitExif6())));
            Assert.InRange(PhotoService.FreeDecodeSlots, 0, PhotoService.DecodePermits);
        }
        finally
        {
            gate.Release();
        }
    }

    [Fact]
    public void The_store_uploads_authenticated_never_public_and_never_logs()
    {
        var src = File.ReadAllText(Path.Combine(RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(),
            "RentNearBy.Infrastructure", "Services", "FacePhotos", "FacePhotoStore.cs"));
        Assert.Contains("Type = FacePhotoPaths.DeliveryType", src);
        Assert.DoesNotContain("SecureUrl", src);
        var save = src[src.IndexOf("SaveFrameAsync", StringComparison.Ordinal)..];
        Assert.True(save.IndexOf("PrepareAsync(input)", StringComparison.Ordinal) < save.IndexOf("UploadAsync(", StringComparison.Ordinal), "frames are re-encoded before any upload");
        Assert.DoesNotContain("Log", src.Replace("Logging", string.Empty));
        Assert.DoesNotContain("ProcessImageAsync(", src.Replace("ProcessImageOwnGateAsync(", string.Empty));
    }

    [Fact]
    public async Task The_fake_store_refuses_a_foreign_path_like_the_real_one()
    {
        var store = new RecordingFacePhotoStore();
        var path = await store.SaveFrameAsync(User, Check, new MemoryStream([1, 2, 3]));
        Assert.Equal([1, 2, 3], await store.ReadAsync(User, path));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(Other, path));
        var approved = await store.CopyToApprovedAsync(User, path);
        Assert.True(FacePhotoPaths.IsApproved(approved, User));
        Assert.Contains(path, store.Files.Keys);
    }
}
