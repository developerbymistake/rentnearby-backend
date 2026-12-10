using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FaceApi;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.FaceGaps;

// BE-32 (kill switches) and the EF-model side of the face indexes. No database: a scope factory that counts or throws, and the design-time model.
public class FaceFlagAndModelTests
{
    private sealed class CountingScopes : IServiceScopeFactory
    {
        public int Created;
        public IServiceScope CreateScope()
        {
            Created++;
            throw new InvalidOperationException("db down");
        }
    }

    private static (FaceFlagReader Reader, CountingScopes Scopes, MemoryCache Cache) Rig(bool serverReady = true)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var scopes = new CountingScopes();
        return (new FaceFlagReader(cache, scopes, Options.Create(new FaceOptions { Enabled = serverReady }), NullLogger<FaceFlagReader>.Instance), scopes, cache);
    }

    [Fact]
    public async Task A_read_error_means_off_and_is_not_cached()
    {
        var (reader, scopes, _) = Rig();
        Assert.False(await reader.VerifyEnabledAsync());
        Assert.False(await reader.GateEnabledAsync());
        Assert.False(await reader.VerifyEnabledAsync());
        Assert.Equal(3, scopes.Created);
    }

    [Fact]
    public async Task A_cached_answer_is_served_without_a_database_read()
    {
        var (reader, scopes, cache) = Rig();
        cache.Set("face_flag_verify", true);
        cache.Set("face_flag_gate", true);
        Assert.True(await reader.VerifyEnabledAsync());
        Assert.True(await reader.GateEnabledAsync());
        Assert.Equal(0, scopes.Created);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_gate_blocks_nobody_while_no_one_can_get_verified(bool serverReady, bool checkOn)
    {
        var (reader, _, cache) = Rig(serverReady);
        cache.Set("face_flag_verify", checkOn);
        cache.Set("face_flag_gate", true);
        Assert.False(await reader.GateEnabledAsync());
    }

    [Fact]
    public async Task Invalidate_drops_both_cached_answers_so_the_next_read_goes_to_the_database()
    {
        var (reader, scopes, cache) = Rig();
        cache.Set("face_flag_verify", true);
        cache.Set("face_flag_gate", true);
        reader.Invalidate();
        Assert.False(await reader.VerifyEnabledAsync());
        Assert.False(await reader.GateEnabledAsync());
        Assert.Equal(2, scopes.Created);
    }

    [Fact]
    public void The_cache_window_is_short_and_a_config_value_so_a_worker_sees_an_admin_toggle()
    {
        Assert.InRange(new FaceOptions().FlagCacheSeconds, 1, 60);
    }

    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    [Fact]
    public void The_switch_audits_inside_the_save_and_drops_the_flag_cache_after_it()
    {
        var sw = Src("RentNearBy.Api", "Handlers", "AdminFeatureSwitch.cs");
        var before = sw.IndexOf("await beforeSave(flag)", StringComparison.Ordinal);
        var save = sw.IndexOf("SaveChangesAsync()", StringComparison.Ordinal);
        var after = sw.IndexOf("onChanged()", StringComparison.Ordinal);
        Assert.True(before > 0 && save > before && after > save, "audit row, then save, then cache invalidate");
        var face = Src("RentNearBy.Api", "Handlers", "AdminFaceHandlers.cs");
        Assert.Contains("flags.Invalidate", face);
        Assert.Contains("AdminAuditActions.FaceSwitch", face);
    }

    [Fact]
    public void Both_switches_are_admin_only_and_seeded_on()
    {
        var lines = Src("RentNearBy.Api", "Endpoints", "AdminEndpoints.cs").Split('\n').Where(l => l.Contains("AdminFaceHandlers.")).ToList();
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Contains("\"AdminOnly\"", l));
        var seeder = Src("RentNearBy.Infrastructure", "Data", "DataSeeder.cs");
        var block = seeder[seeder.IndexOf("FaceVerifyEnabled, AppFeatureKeys.FaceGate", StringComparison.Ordinal)..];
        Assert.Contains("IsEnabled = true", block[..400]);
    }

    private static IEntityType Entity<T>()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=unused", o => o.UseNetTopologySuite()).Options);
        return db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(T))!;
    }

    [Fact]
    public void The_review_and_queue_indexes_are_partial_and_ordered_for_a_keyset_page()
    {
        var e = Entity<FaceCheck>();
        var review = e.GetIndexes().Single(i => i.GetDatabaseName() == "ix_facechecks_review");
        Assert.Equal("\"State\" = 'AwaitingAdmin'", review.GetFilter());
        Assert.Equal([nameof(FaceCheck.CreatedAt), nameof(FaceCheck.Id)], review.Properties.Select(p => p.Name));
        var queue = e.GetIndexes().Single(i => i.GetDatabaseName() == "ix_facechecks_queue");
        Assert.Equal("\"State\" = 'Queued'", queue.GetFilter());
        Assert.Equal([nameof(FaceCheck.CreatedAt), nameof(FaceCheck.Id)], queue.Properties.Select(p => p.Name));
    }

    [Fact]
    public void One_idempotency_key_per_user_is_a_unique_index_and_one_verification_per_user_is_the_key()
    {
        var e = Entity<FaceCheck>();
        var unique = e.GetIndexes().Single(i => i.GetDatabaseName() == "ux_facechecks_user_key");
        Assert.True(unique.IsUnique);
        Assert.Equal([nameof(FaceCheck.UserId), nameof(FaceCheck.IdempotencyKey)], unique.Properties.Select(p => p.Name));
        var v = Entity<FaceVerification>();
        Assert.Equal([nameof(FaceVerification.UserId)], v.FindPrimaryKey()!.Properties.Select(p => p.Name));
    }

    [Fact]
    public void The_state_decision_and_rejected_clean_checks_exist_and_the_user_status_check_too()
    {
        var names = Entity<FaceCheck>().GetCheckConstraints().Select(c => c.Name).ToList();
        Assert.Contains("ck_facechecks_state", names);
        Assert.Contains("ck_facechecks_decision", names);
        Assert.Contains("ck_facechecks_rejected_clean", names);
        Assert.Contains("ck_users_facestatus", Entity<User>().GetCheckConstraints().Select(c => c.Name));
    }

    [Fact]
    public void The_frame_expiry_and_deletion_retry_indexes_are_partial()
    {
        Assert.Equal("\"FramesExpireAt\" IS NOT NULL", Entity<FaceCheck>().GetIndexes().Single(i => i.GetDatabaseName() == "ix_facechecks_frames_expiry").GetFilter());
        Assert.Equal("\"DoneAt\" IS NULL", Entity<CloudinaryDeletion>().GetIndexes().Single(i => i.GetDatabaseName() == "ix_cloudinarydeletions_due").GetFilter());
    }
}
