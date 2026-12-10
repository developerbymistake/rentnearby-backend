using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceAdmin;
using RentNearBy.Infrastructure.Services.FaceApi;
using RentNearBy.Infrastructure.Services.FaceModels;
using RentNearBy.Infrastructure.Services.FaceStages;
using RentNearBy.Infrastructure.Services.FaceWorker;
using RentNearBy.Tests.FaceWorker;

namespace RentNearBy.Tests.FaceGaps;

// Readiness, safe model loading, the device attempt of an Error end, and the admin flags. No database, no models.
public class FaceReadinessTests
{
    private static readonly (string, string)[] Integrity =
    [
        ("PlayIntegrity:PackageName", "com.example.app"), ("PlayIntegrity:ServiceAccountJson", "{}"), ("PlayIntegrity:CertDigests:0", "AA:BB"),
    ];

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static FaceModelState Broken() => new(() => throw new FaceModelException("Model file for 'detector' is missing."));

    private static FaceModelState Loaded() => new(() => new FakeFaceModels().AsSet());

    private static string? Missing(IConfiguration config, FaceModelState? state, bool enabled = true, string role = FaceRoles.Both)
    {
        var services = new ServiceCollection();
        if (state is not null) services.AddSingleton(state);
        return new FaceReadiness(Options.Create(new FaceOptions { Enabled = enabled, Role = role }), config, services.BuildServiceProvider()).Missing();
    }

    [Fact]
    public void Ready_needs_the_switch_Play_Integrity_and_loaded_models()
    {
        Assert.Equal(FaceReadiness.Disabled, Missing(Config(Integrity), Loaded(), enabled: false));
        Assert.Equal(FaceReadiness.Integrity, Missing(Config(), Loaded()));
        Assert.Equal(FaceReadiness.Integrity, Missing(Config(Integrity[..2]), Loaded()));
        Assert.Equal(FaceReadiness.Models, Missing(Config(Integrity), Broken()));
        Assert.Null(Missing(Config(Integrity), Loaded()));
    }

    [Fact]
    public void An_api_only_process_does_not_ask_for_models_and_a_fake_runner_needs_nothing()
    {
        Assert.Null(Missing(Config(Integrity), Broken(), role: FaceRoles.Api));
        Assert.Null(Missing(Config(("Face:Worker:Runner", "fake")), Broken()));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_bad_model_file_never_throws_and_is_tried_again_after_a_pause()
    {
        var clock = new Clock();
        var calls = 0;
        var good = false;
        var state = new FaceModelState(() => { calls++; return good ? new FakeFaceModels().AsSet() : throw new FaceModelException("bad"); }, null, clock);
        Assert.Null(state.TryGet());
        Assert.Null(state.TryGet());
        Assert.Equal(1, calls);
        Assert.Throws<FaceModelException>(() => state.Get());
        good = true;
        clock.Now += FaceModelState.RetryAfter;
        Assert.NotNull(state.TryGet());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_host_starts_and_consumers_build_with_a_missing_model_directory()
    {
        var config = Config(("Face:Models:Dir", Path.Combine(Path.GetTempPath(), "no-such-face-models")), ("Face:Role", "both"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new Env());
        services.AddOptions<FaceOptions>().Configure(o => { o.Enabled = true; o.Role = FaceRoles.Both; });
        services.AddFaceModels(config);
        using var provider = services.BuildServiceProvider();
        var set = provider.GetRequiredService<IFaceModelSet>();
        var startup = new FaceModelStartupLoad(provider.GetRequiredService<IOptions<FaceOptions>>(), provider, NullLogger<FaceModelStartupLoad>.Instance);
        await startup.StartAsync(default);
        Assert.Throws<FaceModelException>(() => set.ModelVersion);
    }

    [Fact]
    public async Task The_worker_and_the_photo_recheck_keep_running_without_models()
    {
        var config = Config([.. Integrity, ("Face:Role", "worker"), ("Face:Enabled", "false"),
            ("Face:Models:Dir", Path.Combine(Path.GetTempPath(), "no-such-face-models")), ("DATABASE_URL", "Host=localhost;Database=unused;Username=u;Password=p"),
            ("CLOUDINARY_FACE_CLOUD_NAME", "face-test"), ("CLOUDINARY_FACE_API_KEY", "1"), ("CLOUDINARY_FACE_API_SECRET", "x")]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new Env());
        services.AddSingleton(config);
        RentNearBy.Api.Extensions.FaceWorkerHost.Configure(services, config);
        services.PostConfigure<FaceOptions>(o => o.Enabled = true);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(FaceReadiness.Models, provider.GetRequiredService<IFaceReadiness>().Missing());

        var hosted = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .Where(h => h is FaceModelStartupLoad or FaceWorkerService or FacePhotoRecheckService).ToList();
        Assert.Equal(3, hosted.Count);
        foreach (var service in hosted) await service.StartAsync(default);
        await Task.Delay(300);
        foreach (var run in hosted.OfType<Microsoft.Extensions.Hosting.BackgroundService>().Select(s => s.ExecuteTask!))
            Assert.False(run.IsCompleted);
        foreach (var service in hosted) await service.StopAsync(default);
    }

    private sealed class Env : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Theory]
    [InlineData(FaceCheckStates.Error, true)]
    [InlineData(FaceCheckStates.AutoRejected, false)]
    [InlineData(FaceCheckStates.AwaitingAdmin, false)]
    public async Task Only_a_check_that_ended_without_an_answer_gives_the_device_attempt_back(string state, bool released)
    {
        var limiter = new InMemoryRateLimitService();
        var taken = await limiter.CheckAsync("face:dev", 1, TimeSpan.FromHours(24));
        var sessions = new MemoryFaceSessionStore();
        var check = Guid.NewGuid();
        await sessions.SetPayloadAsync(check, $"{{\"deviceKey\":\"face:dev\",\"deviceToken\":\"{taken.Token}\"}}", TimeSpan.FromMinutes(5));
        var services = new ServiceCollection().BuildServiceProvider();
        var settler = new FaceCheckSettler(services.GetRequiredService<IServiceScopeFactory>(), sessions, [], Options.Create(new FaceOptions()),
            NullLogger<FaceCheckSettler>.Instance, limiter: limiter);
        await settler.SettleAsync(Guid.NewGuid(), check, "k:1", state);
        Assert.Equal(released, (await limiter.CheckAsync("face:dev", 1, TimeSpan.FromHours(24))).IsAllowed);
        Assert.Null(await sessions.GetPayloadAsync(check));
    }

    [Fact]
    public void The_new_admin_flags_and_the_per_photo_answer()
    {
        var o = new FaceAdminOptions();
        Assert.Equal([FaceAdminRules.FlagPhotoMismatch, FaceAdminRules.FlagFlatFace, FaceAdminRules.FlagLandmarkMismatch],
            FaceAdminRules.Flags(false, false, 0.9f, 1, o, photoMismatch: true, flatFace: true, landmarkMismatch: true));
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), added = Guid.NewGuid();
        Guid[] compared = [a, b, c];
        Assert.Equal(FaceAdminRules.PhotoMatch, FaceAdminRules.PhotoCheck(a, compared, [b], [c]));
        Assert.Equal(FaceAdminRules.PhotoNoFace, FaceAdminRules.PhotoCheck(b, compared, [b], [c]));
        Assert.Equal(FaceAdminRules.PhotoNoMatch, FaceAdminRules.PhotoCheck(c, compared, [b], [c]));
        Assert.Equal(FaceAdminRules.PhotoNotChecked, FaceAdminRules.PhotoCheck(added, compared, [b], [c]));
    }

    [Fact]
    public void The_admin_push_tells_only_about_a_newly_arrived_check()
    {
        var at = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(FaceReviewAdminPush.IsNews(at, DateTime.MinValue));
        Assert.False(FaceReviewAdminPush.IsNews(at, at));
        Assert.False(FaceReviewAdminPush.IsNews(null, DateTime.MinValue));
        Assert.True(FaceReviewAdminPush.IsNews(at.AddSeconds(1), at));
    }

    [Fact]
    public void A_later_photo_check_reads_only_marked_photos_of_verified_users_and_never_removes_a_tick_without_the_lock()
    {
        Assert.Contains("\"FaceRecheckDue\"", FacePhotoRecheckService.CandidatesSql);
        Assert.Contains("\"FaceStatus\" = 'Verified'", FacePhotoRecheckService.CandidatesSql);
        Assert.Contains("\"EmbeddingModel\" = @model", FacePhotoRecheckService.CandidatesSql);
        var src = File.ReadAllText(Path.Combine(Trips.CompletionCounterGuardTests.Root(), "RentNearBy.Infrastructure", "Services", "FaceAdmin", "FacePhotoRecheckService.cs"));
        var body = src[src.IndexOf("private async Task CheckAsync", StringComparison.Ordinal)..];
        int At(string s) => body.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("LoadAsync") < At("BeginTransactionAsync"));
        Assert.True(At("BeginTransactionAsync") < At("LockUserSql"));
        Assert.True(At("LockUserSql") < At("StillVerifiedSql"));
        Assert.True(At("StillVerifiedSql") < At("ResetStatusSql"));
        Assert.True(At("ResetStatusSql") < At("CommitAsync"));
    }

    [Fact]
    public void A_photo_shows_the_person_when_any_face_in_it_matches_and_never_without_a_face()
    {
        var o = new FaceStageOptions();
        float[] person = [1, 0, 0], same = [0.9f, 0.1f, 0], other = [0, 1, 0];
        Assert.True(FacePhotoMatch.Shows(person, [other, same], o.RejectBelowMatch));
        Assert.False(FacePhotoMatch.Shows(person, [other], o.RejectBelowMatch));
        Assert.False(FacePhotoMatch.Shows(person, [], o.RejectBelowMatch));
    }
}
