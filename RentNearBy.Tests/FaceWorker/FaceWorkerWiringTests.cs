using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RentNearBy.Api.Extensions;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// BE-16: options rules, the schema delta (Attempt + the Running index), what each role registers, the compose service.
public class FaceWorkerWiringTests
{
    private static IConfiguration Config(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build();

    [Fact]
    public void The_defaults_are_valid_and_the_fake_runner_is_refused_in_Production()
    {
        Assert.Empty(FaceWorkerOptionsRules.Problems(new FaceWorkerOptions(), "Production"));
        Assert.NotEmpty(FaceWorkerOptionsRules.Problems(new FaceWorkerOptions { RetryDelaySeconds = -1 }, "Production"));
        Assert.NotEmpty(FaceWorkerOptionsRules.Problems(new FaceWorkerOptions { QueuedMaxSeconds = 10 }, "Production"));
        var fake = new FaceWorkerOptions { Runner = FaceWorkerOptions.RunnerFake };
        Assert.Contains(FaceWorkerOptionsRules.Problems(fake, "Production"), p => p.Contains("Production"));
        Assert.Contains(FaceWorkerOptionsRules.Problems(fake, null), p => p.Contains("Production"));
        Assert.Empty(FaceWorkerOptionsRules.Problems(fake, "Staging"));
    }

    [Theory]
    [InlineData(nameof(FaceWorkerOptions.StaleRunningSeconds), 90)]
    [InlineData(nameof(FaceWorkerOptions.MaxAttempts), 0)]
    [InlineData(nameof(FaceWorkerOptions.MaxAttempts), 9)]
    [InlineData(nameof(FaceWorkerOptions.ReviewDays), 0)]
    [InlineData(nameof(FaceWorkerOptions.IdlePollMilliseconds), 1)]
    [InlineData(nameof(FaceWorkerOptions.SweepBatch), 0)]
    public void A_bad_value_stops_the_process_at_startup(string property, int value)
    {
        var o = new FaceWorkerOptions();
        typeof(FaceWorkerOptions).GetProperty(property)!.SetValue(o, value);
        Assert.NotEmpty(FaceWorkerOptionsRules.Problems(o, "Production"));
    }

    [Fact]
    public void FaceChecks_has_the_Attempt_column_and_the_Running_partial_index()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=unused", o => o.UseNetTopologySuite()).Options);
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FaceCheck))!;
        var attempt = entity.FindProperty(nameof(FaceCheck.Attempt))!;
        Assert.Equal("smallint", attempt.GetColumnType());
        Assert.Equal((short)0, attempt.GetDefaultValue());
        var index = entity.GetIndexes().Single(i => i.GetDatabaseName() == "ix_facechecks_running");
        Assert.Equal("\"State\" = 'Running'", index.GetFilter());
        Assert.Equal([nameof(FaceCheck.StartedAt)], index.Properties.Select(p => p.Name));
        Assert.NotNull(entity.GetIndexes().SingleOrDefault(i => i.GetDatabaseName() == "ix_facechecks_queue" && i.GetFilter() == "\"State\" = 'Queued'"));
    }

    [Fact]
    public void An_api_process_registers_the_worker_services_and_hosts_only_the_sweeper()
    {
        var services = new ServiceCollection();
        services.AddFaceWorker(Config(("Face:Role", "api")));
        Assert.Equal([typeof(FaceStaleSweeper)], services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList());
        Assert.Contains(services, d => d.ServiceType == typeof(IFaceWorkStore));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IFaceStageRunner));
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("both")]
    public void A_worker_or_both_process_hosts_the_loop_the_sweeper_and_the_stats_line(string role)
    {
        var services = new ServiceCollection();
        services.AddFaceWorker(Config(("Face:Role", role)));
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();
        Assert.Equal([typeof(FaceWorkerService), typeof(FaceStaleSweeper), typeof(FaceWorkerStatsService)], hosted);
    }

    [Fact]
    public void The_fake_runner_is_registered_only_when_asked_for()
    {
        var fake = new ServiceCollection();
        fake.AddFaceWorker(Config(("Face:Role", "worker"), ("Face:Worker:Runner", "fake")));
        Assert.Contains(fake, d => d.ServiceType == typeof(IFaceStageRunner) && d.ImplementationType == typeof(FakeFaceStageRunner));
        var real = new ServiceCollection();
        real.AddFaceWorker(Config(("Face:Role", "worker")));
        Assert.DoesNotContain(real, d => d.ServiceType == typeof(IFaceStageRunner));
    }

    [Fact]
    public void The_worker_host_registers_no_other_background_service_and_no_web_parts()
    {
        var services = new ServiceCollection();
        FaceWorkerHost.Configure(services, Config(("Face:Role", "worker"), ("DATABASE_URL", "Host=localhost;Database=unused;Username=u;Password=p")));
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType?.Name).ToHashSet();
        var allowed = new HashSet<string?>
        {
            "FaceStoreStartupCheck", "FaceCleanupService", "FaceCheckPurgeService", "FaceModelStartupLoad",
            "FaceWorkerService", "FaceStaleSweeper", "FaceWorkerStatsService", "FaceReembedService", "FacePhotoRecheckService",
        };
        Assert.True(hosted.IsSubsetOf(allowed), string.Join(", ", hosted.Except(allowed)));
        Assert.Contains("FaceWorkerService", hosted);
        Assert.DoesNotContain(services, d => d.ServiceType.Name.Contains("Outbox") || d.ServiceType.Name.Contains("Jwt"));
    }

    [Fact]
    public void Every_hosted_service_of_the_worker_host_can_be_built_from_its_registrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new FakeEnvironment());
        var config = Config(("Face:Role", "worker"), ("Face:Enabled", "false"), ("Face:Worker:Runner", "fake"),
            ("DATABASE_URL", "Host=localhost;Database=unused;Username=u;Password=p"), ("Face:Models:UseFake", "true"));
        services.AddSingleton(config);
        FaceWorkerHost.Configure(services, config);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var hosted = provider.GetServices<IHostedService>().Select(h => h.GetType().Name).ToList();
        Assert.Contains("FaceWorkerService", hosted);
        Assert.Contains("FaceStaleSweeper", hosted);
        Assert.NotNull(provider.GetRequiredService<IFaceStageRunner>());
        Assert.NotNull(provider.GetRequiredService<IFaceSessionStore>());
        Assert.NotNull(provider.GetRequiredService<IFaceFlags>());
        Assert.NotNull(provider.GetRequiredService<RentNearBy.Infrastructure.Services.FaceWorker.IFaceCheckProcessor>());
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Staging";
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public void The_worker_host_refuses_to_start_without_Redis_outside_Development()
    {
        Assert.NotEmpty(FaceWorkerHost.Problems(Config(), "Production"));
        Assert.NotEmpty(FaceWorkerHost.Problems(Config(), null));
        Assert.Empty(FaceWorkerHost.Problems(Config(("REDIS_URL", "redis://localhost:6379")), "Production"));
        Assert.Empty(FaceWorkerHost.Problems(Config(), "Development"));
    }

    [Fact]
    public void The_worker_role_is_read_from_the_environment_style_key_and_the_command_line()
    {
        Assert.True(FaceWorkerHost.IsWorkerRole(["--Face:Role=worker"]));
        Assert.False(FaceWorkerHost.IsWorkerRole(["--Face:Role=api"]));
        Assert.False(FaceWorkerHost.IsWorkerRole([]));
    }

    private static string Compose() => File.ReadAllText(Path.Combine(RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(), "docker-compose.yml"));

    [Fact]
    public void Compose_has_a_face_worker_service_with_a_cpu_limit_no_port_and_only_its_own_secrets()
    {
        var text = Compose().Replace("\r\n", "\n");
        var worker = text[text.IndexOf("  face-worker:", StringComparison.Ordinal)..];
        Assert.Contains("Face__Role: worker", worker);
        Assert.Contains("cpus: ${FACE_WORKER_CPUS", worker);
        Assert.Contains("mem_limit:", worker);
        Assert.Contains("stop_grace_period: 30s", worker);
        Assert.Contains("image: rentnearby_api:latest", worker);
        Assert.DoesNotContain("ports:", worker);
        Assert.DoesNotContain("expose:", worker);
        Assert.Contains("PlayIntegrity__ServiceAccountJson", worker);
        Assert.Contains("PlayIntegrity__CertDigests__0", worker);
        foreach (var other in new[] { "Jwt__Key", "RAZORPAY", "PLAY_ACCOUNT_ID_SALT", "PLAY_RTDN", "PlayBilling", "IDENTITY_ENCRYPTION_KEY", "ATLAS_", "CLOUDINARY_API_SECRET", "CLOUDINARY_CLOUD_NAME" })
            Assert.DoesNotContain(other, worker);
        Assert.Contains("Face__Role: api", text[..text.IndexOf("  face-worker:", StringComparison.Ordinal)]);
    }
}
