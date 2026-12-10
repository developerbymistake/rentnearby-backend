using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Middleware;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.PhotoSafety;
using RentNearBy.Tests.Trips;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Photos;

// The unsafe photo check on upload: off without a model, refuses from the threshold up, never passes when it cannot run.
public class PhotoSafetyTests
{
    private static readonly PhotoSafetyManifest Manifest = new("fake", "1", "m.onnx", new string('0', 64), 448,
        [0.48145466f, 0.4578275f, 0.40821073f], [0.26862954f, 0.26130258f, 0.27577711f], ["neutral", "low", "medium", "high"]);

    private sealed class FakeModel(Func<float[], CancellationToken, float[]> run, PhotoSafetyManifest? manifest = null) : IPhotoSafetyModel
    {
        public PhotoSafetyManifest Manifest { get; } = manifest ?? PhotoSafetyTests.Manifest;
        public float[] Logits(float[] chw, CancellationToken ct) => run(chw, ct);
        public void Dispose() { }
    }

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static PhotoSafetyOptions On(int queueWait = 5)
        => new() { ModelDir = "set", QueueWaitSeconds = queueWait };

    private sealed class FakeStore(PhotoSafetyState state) : IPhotoSafetyStore
    {
        public PhotoSafetyState State { get; set; } = state;
        public List<bool> Counted { get; } = [];
        public Task<PhotoSafetyState> GetAsync() => Task.FromResult(State);
        public void Invalidate() { }
        public Task CountAsync(bool refused)
        {
            Counted.Add(refused);
            return Task.CompletedTask;
        }
    }

    private static float[] Logits(double neutral, double low, double medium, double high)
        => [(float)Math.Log(neutral), (float)Math.Log(low), (float)Math.Log(medium), (float)Math.Log(high)];

    private static float[] Clean => Logits(0.97, 0.01, 0.01, 0.01);

    private static PhotoSafetyCheck Check(float[] logits, double threshold = 0.4)
        => new(On(), load: () => new FakeModel((_, _) => logits), store: new FakeStore(new(true, threshold)));

    private static MemoryStream Jpeg() => new(TestImages.SmallJpeg());

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static PhotoService Photos(IPhotoSafetyCheck safety) => new(Config(
        ("Cloudinary:CloudName", "unit"), ("Cloudinary:ApiKey", "unit"), ("Cloudinary:ApiSecret", "unit")), safety);

    [Fact]
    public void Defaults_are_no_model_folder_and_a_switched_on_check_at_0_40()
    {
        Assert.Equal(string.Empty, PhotoSafetyOptions.From(Config()).ModelDir);
        Assert.Equal(new PhotoSafetyState(true, 0.40), PhotoSafetyState.Default);
    }

    [Fact]
    public void Folder_comes_from_the_environment_name_and_threads_from_the_section()
    {
        var o = PhotoSafetyOptions.From(Config(("PHOTO_SAFETY_MODEL_DIR", "/safety_models"), ("PhotoSafety:OnnxThreads", "4")));
        Assert.Equal("/safety_models", o.ModelDir);
        Assert.Equal(4, o.OnnxThreads);
    }

    [Theory]
    [InlineData("OnnxThreads", "0")]
    [InlineData("Concurrency", "0")]
    [InlineData("TimeoutSeconds", "0")]
    public void A_bad_number_stops_the_start(string key, string value)
        => Assert.Throws<InvalidOperationException>(() => PhotoSafetyOptions.From(Config(($"PhotoSafety:{key}", value))));

    [Fact]
    public async Task Without_a_model_folder_nothing_is_loaded_or_read()
    {
        using var check = new PhotoSafetyCheck(new PhotoSafetyOptions(), load: () => throw new InvalidOperationException("must not load"));
        await check.EnsureAllowedAsync(new MemoryStream(TestImages.Garbage()));
        Assert.Equal("off", check.State());
    }

    [Theory]
    [InlineData(0.5, true)]
    [InlineData(0.51, false)]
    public async Task Medium_plus_high_from_the_threshold_up_is_refused(double threshold, bool refused)
    {
        using var check = Check([0f, 0f, 0f, 0f], threshold);
        var error = await Record.ExceptionAsync(() => check.EnsureAllowedAsync(Jpeg()));
        if (refused) Assert.IsType<PhotoRejectedException>(error);
        else Assert.Null(error);
    }

    [Fact]
    public async Task A_switched_off_check_lets_the_photo_pass_without_running_or_counting()
    {
        var store = new FakeStore(new(false, 0.40));
        using var check = new PhotoSafetyCheck(On(), load: () => throw new InvalidOperationException("must not load"), store: store);
        await check.EnsureAllowedAsync(Jpeg());
        Assert.Empty(store.Counted);
    }

    [Fact]
    public async Task A_changed_setting_is_used_by_the_next_check_and_every_judged_photo_is_counted()
    {
        var store = new FakeStore(new(true, 0.90));
        using var check = new PhotoSafetyCheck(On(), load: () => new FakeModel((_, _) => Logits(0.1, 0.1, 0.4, 0.4)), store: store);
        await check.EnsureAllowedAsync(Jpeg());
        store.State = new(true, 0.50);
        await Assert.ThrowsAsync<PhotoRejectedException>(() => check.EnsureAllowedAsync(Jpeg()));
        Assert.Equal([false, true], store.Counted);
    }

    [Fact]
    public async Task A_check_that_cannot_run_counts_nothing()
    {
        var store = new FakeStore(PhotoSafetyState.Default);
        using var check = new PhotoSafetyCheck(On(), load: () => throw new InvalidDataException("sha256"), store: store);
        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => check.EnsureAllowedAsync(Jpeg()));
        Assert.Empty(store.Counted);
    }

    [Fact]
    public void The_score_counts_medium_and_high_only()
    {
        Assert.Equal(0.05, PhotoSafetyCheck.Score(Logits(0.05, 0.90, 0.03, 0.02)), 5);
        Assert.Equal(0.90, PhotoSafetyCheck.Score(Logits(0.05, 0.05, 0.40, 0.50)), 5);
    }

    [Fact]
    public async Task A_passed_photo_keeps_its_stream_at_the_start()
    {
        using var check = Check(Clean);
        var stream = Jpeg();
        await check.EnsureAllowedAsync(stream);
        Assert.Equal(0, stream.Position);
        Assert.Equal("ready", check.State());
    }

    [Fact]
    public async Task A_model_that_cannot_load_refuses_and_is_tried_again_after_a_pause()
    {
        var loads = 0;
        var clock = new MovingClock();
        using var check = new PhotoSafetyCheck(On(), clock: clock,
            load: () => ++loads < 2 ? throw new InvalidDataException("sha256") : new FakeModel((_, _) => Clean));

        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => check.EnsureAllowedAsync(Jpeg()));
        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => check.EnsureAllowedAsync(Jpeg()));
        Assert.Equal(1, loads);
        Assert.Equal("not_ready", check.State());

        clock.Now += PhotoSafetyCheck.LoadRetryAfter;
        await check.EnsureAllowedAsync(Jpeg());
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task A_failing_run_or_an_unusable_answer_never_passes()
    {
        using var broken = new PhotoSafetyCheck(On(), load: () => new FakeModel((_, _) => throw new InvalidOperationException("boom")));
        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => broken.EnsureAllowedAsync(Jpeg()));
        Assert.Equal(1, broken.FreeSlots);

        using var nan = Check([float.NaN, 0f, 0f, 0f]);
        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => nan.EnsureAllowedAsync(Jpeg()));
    }

    [Fact]
    public async Task A_slow_run_times_out_and_keeps_its_slot_until_it_really_ends()
    {
        using var release = new ManualResetEventSlim();
        using var check = new PhotoSafetyCheck(On(queueWait: 0), timeout: TimeSpan.FromMilliseconds(200),
            load: () => new FakeModel((_, _) => { release.Wait(); return Clean; }));

        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => check.EnsureAllowedAsync(Jpeg()));
        Assert.Equal(0, check.FreeSlots);
        await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => check.EnsureAllowedAsync(Jpeg()));

        release.Set();
        for (var i = 0; i < 100 && check.FreeSlots == 0; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(1, check.FreeSlots);
    }

    [Fact]
    public async Task A_running_check_holds_no_image_decode_slot()
    {
        using var release = new ManualResetEventSlim();
        var running = 0;
        var options = On();
        options.Concurrency = PhotoService.DecodePermits;
        using var check = new PhotoSafetyCheck(options, load: () => new FakeModel((_, _) =>
        {
            Interlocked.Increment(ref running);
            release.Wait();
            return Logits(0.1, 0.1, 0.4, 0.4);
        }));
        var photos = Photos(check);
        var uploads = Enumerable.Range(0, PhotoService.DecodePermits)
            .Select(_ => Task.Run(() => photos.SaveProfilePhotoAsync(Jpeg(), "a.jpg", Guid.NewGuid()))).ToList();
        for (var i = 0; i < 500 && Volatile.Read(ref running) < PhotoService.DecodePermits; i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(PhotoService.DecodePermits, running);

        using (var other = await PhotoService.ProcessImageAsync(Jpeg()).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
            Assert.True(other.Length > 0);

        release.Set();
        foreach (var upload in uploads) await Assert.ThrowsAsync<PhotoRejectedException>(() => upload);
    }

    [Fact]
    public async Task Profile_and_listing_photos_are_refused_before_cloudinary()
    {
        using var check = Check(Logits(0.1, 0.1, 0.4, 0.4));
        var photos = Photos(check);
        await Assert.ThrowsAsync<PhotoRejectedException>(() => photos.SaveProfilePhotoAsync(Jpeg(), "a.jpg", Guid.NewGuid()));
        await Assert.ThrowsAsync<PhotoRejectedException>(() => photos.SavePhotoAsync(Jpeg(), "a.jpg", Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void Only_the_plate_proof_skips_the_check_among_listing_uploads()
    {
        var taxi = File.ReadAllText(Path.Combine(CompletionCounterGuardTests.Root(), "RentNearBy.Api", "Handlers", "TaxiHandlers.cs"));
        var plate = taxi.IndexOf("Task<IResult> UploadPlatePhoto(", StringComparison.Ordinal);
        var proof = taxi.IndexOf("SaveProofPhotoAsync(", StringComparison.Ordinal);
        Assert.True(plate > 0 && proof > plate && proof == taxi.LastIndexOf("SaveProofPhotoAsync(", StringComparison.Ordinal));
        Assert.True(taxi.IndexOf("SavePhotoAsync(", StringComparison.Ordinal) > proof);
        Assert.DoesNotContain("SaveProofPhotoAsync",
            File.ReadAllText(Path.Combine(CompletionCounterGuardTests.Root(), "RentNearBy.Api", "Handlers", "StayHandlers.cs")));
    }

    private sealed class RefuseAll : IPhotoService
    {
        public int Tried { get; private set; }
        public Task<(string url, string filePath)> SaveProfilePhotoAsync(Stream s, string f, Guid u) { Tried++; throw new PhotoRejectedException(); }
        public Task<(string url, string filePath)> SavePhotoAsync(Stream s, string f, Guid u, Guid l) => throw new PhotoRejectedException();
        public Task<(string url, string filePath)> SaveBannerAsync(Stream s, string f, Guid d) => throw new NotSupportedException();
        public Task DeletePhotoAsync(string filePath) => Task.CompletedTask;
        public Task DeleteRoomPhotosAsync(Guid userId, Guid listingId) => Task.CompletedTask;
        public Task DeleteAllUserPhotosAsync(Guid userId) => Task.CompletedTask;
        public Task<bool> PingAsync() => Task.FromResult(true);
    }

    private static async Task<(int Status, JsonElement Body, IHeaderDictionary Headers)> RunAsync(RequestDelegate next)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            Response = { Body = new MemoryStream() },
        };
        await new ErrorHandlingMiddleware(next, NullLogger<ErrorHandlingMiddleware>.Instance).InvokeAsync(http);
        http.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(http.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        return (http.Response.StatusCode, doc.RootElement.Clone(), http.Response.Headers);
    }

    // Case matters: the app reads the lower case names.
    private static JsonElement Get(JsonElement e, string name) => e.GetProperty(name);

    [Fact]
    public async Task A_batch_names_every_refused_photo()
    {
        var photos = new RefuseAll();
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test"));
        IFormFile File(string name) => new FormFile(Jpeg(), 0, TestImages.SmallJpeg().Length, name, "me.jpg");

        var (status, body, _) = await RunAsync(async _ => await UserPhotoHandlers.PutMyPhotos(File("new1"), File("new2"), null,
            """[{"new":"new1"},{"new":"new2"}]""", caller, null!, photos, PhotoSupport.Service(null!, photos),
            PhotoSupport.Queue(null!, photos), null!, null!, null!));

        Assert.Equal(422, status);
        Assert.Equal(2, photos.Tried);
        var error = Get(body, "error");
        Assert.Equal("PhotoRejected", Get(error, "type").GetString());
        Assert.Equal("Please choose another photo", Get(error, "message").GetString());
        Assert.Equal(["new1", "new2"], Get(Get(body, "data"), "photos").EnumerateArray().Select(p => p.GetString()!).ToArray());
    }

    [Fact]
    public async Task A_single_upload_refusal_is_422_and_cannot_check_is_503_with_retry_after()
    {
        var refused = await RunAsync(_ => throw new PhotoRejectedException());
        Assert.Equal(422, refused.Status);
        Assert.Equal("PhotoRejected", Get(Get(refused.Body, "error"), "type").GetString());

        var down = await RunAsync(_ => throw new PhotoCheckUnavailableException("secret reason"));
        Assert.Equal(503, down.Status);
        Assert.Equal("PhotoCheckUnavailable", Get(Get(down.Body, "error"), "type").GetString());
        Assert.Equal(PhotoCheckUnavailableException.UserMessage, Get(Get(down.Body, "error"), "message").GetString());
        Assert.Equal("10", down.Headers.RetryAfter.ToString());
    }

    [Fact]
    public void The_input_is_squashed_not_cropped_and_normalised()
    {
        using var wide = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(800, 200);
        wide.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++) row[x] = x < 100 ? new(255, 0, 0) : new(0, 0, 255);
            }
        });
        var stream = new MemoryStream();
        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(wide, stream);
        stream.Position = 0;

        var tensor = PhotoSafetyInput.From(stream, Manifest);

        Assert.Equal(3 * 448 * 448, tensor.Length);
        // The left eighth stays red after a squash; a centre crop would have lost it.
        Assert.Equal((1f - Manifest.Mean[0]) / Manifest.Std[0], tensor[224 * 448 + 10], 2);
        Assert.Equal((0f - Manifest.Mean[0]) / Manifest.Std[0], tensor[224 * 448 + 300], 2);
    }

    [Fact]
    public void The_loader_refuses_a_file_that_does_not_match_its_sha256()
    {
        var dir = Directory.CreateTempSubdirectory("photo-safety-");
        try
        {
            Assert.Throws<InvalidDataException>(() => OnnxPhotoSafetyModel.Load(dir.FullName, 1));
            File.WriteAllText(Path.Combine(dir.FullName, "m.onnx"), "not the model");
            File.WriteAllText(Path.Combine(dir.FullName, PhotoSafetyOptions.ManifestFileName),
                JsonSerializer.Serialize(Manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var error = Assert.Throws<InvalidDataException>(() => OnnxPhotoSafetyModel.Load(dir.FullName, 1));
            Assert.Contains("sha256", error.Message);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void A_manifest_with_another_class_order_is_refused()
    {
        var json = JsonSerializer.Serialize(Manifest with { Classes = ["high", "medium", "low", "neutral"] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Throws<InvalidDataException>(() => PhotoSafetyManifest.Parse(json));
    }

    // The registrations of the API: the photo service must get the check, and a folder without a model must refuse.
    [Fact]
    public async Task The_registered_photo_service_refuses_when_the_model_folder_is_unusable()
    {
        var dir = Directory.CreateTempSubdirectory("photo-safety-");
        try
        {
            var config = Config(("PHOTO_SAFETY_MODEL_DIR", dir.FullName), ("Cloudinary:CloudName", "unit"),
                ("Cloudinary:ApiKey", "unit"), ("Cloudinary:ApiSecret", "unit"));
            var services = new ServiceCollection().AddLogging().AddSingleton(config);
            services.AddPhotoSafety(config);
            services.AddScoped<IPhotoService, PhotoService>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var photos = scope.ServiceProvider.GetRequiredService<IPhotoService>();

            await Assert.ThrowsAsync<PhotoCheckUnavailableException>(() => photos.SaveProfilePhotoAsync(Jpeg(), "a.jpg", Guid.NewGuid()));
            Assert.Equal("not_ready", provider.GetRequiredService<IPhotoSafetyCheck>().State());
        }
        finally { dir.Delete(true); }
    }

    // Runs when PHOTO_SAFETY_TEST_MODEL_DIR points at an exported model folder (not part of the repository).
    [Fact]
    public async Task The_real_model_passes_a_plain_picture()
    {
        var dir = Environment.GetEnvironmentVariable("PHOTO_SAFETY_TEST_MODEL_DIR");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(dir), "PHOTO_SAFETY_TEST_MODEL_DIR is not set.");
        using var check = new PhotoSafetyCheck(new PhotoSafetyOptions { ModelDir = dir!, TimeoutSeconds = 60 });
        Assert.NotNull(check.TryLoad());
        await check.EnsureAllowedAsync(Jpeg());
        Assert.Equal("ready", check.State());
    }
}
