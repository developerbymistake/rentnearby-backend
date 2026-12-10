using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Infrastructure.Services.PhotoSafety;
using RentNearBy.Tests.Support;
using RentNearBy.Tests.Trips;
using System.Text.Json;

namespace RentNearBy.Tests.Photos;

// The admin-editable switch and threshold of the unsafe photo check: cache, read errors, validation, admin answer.
public class PhotoSafetySettingTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Store(IMemoryCache cache) : PhotoSafetyStore(cache,
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<PhotoSafetyStore>.Instance)
    {
        public PhotoSafetyState Row { get; set; } = new(true, 0.40);
        public bool Down { get; set; }
        public int Reads { get; private set; }

        protected override Task<PhotoSafetyState> LoadAsync()
        {
            Reads++;
            return Down ? throw new InvalidOperationException("database down") : Task.FromResult(Row);
        }
    }

    private static MemoryCache Cache(FakeSystemClock clock) => new(Options.Create(new MemoryCacheOptions { Clock = clock }));

    private sealed class FakeSystemClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
    }

    [Fact]
    public async Task The_value_is_cached_and_another_instance_sees_a_change_when_the_cache_expires()
    {
        var clock = new FakeSystemClock();
        using var cache = Cache(clock);
        var store = new Store(cache);
        Assert.Equal(0.40, (await store.GetAsync()).Threshold);
        store.Row = new(false, 0.60);
        Assert.Equal(0.40, (await store.GetAsync()).Threshold);
        Assert.Equal(1, store.Reads);

        clock.UtcNow += PhotoSafetyStore.CacheFor + TimeSpan.FromSeconds(1);
        Assert.Equal(new PhotoSafetyState(false, 0.60), await store.GetAsync());
    }

    [Fact]
    public async Task Invalidate_reads_again_at_once()
    {
        using var cache = Cache(new FakeSystemClock());
        var store = new Store(cache);
        await store.GetAsync();
        store.Row = new(true, 0.70);
        store.Invalidate();
        Assert.Equal(0.70, (await store.GetAsync()).Threshold);
    }

    [Fact]
    public async Task A_read_error_never_switches_the_check_off()
    {
        var clock = new FakeSystemClock();
        using var cache = Cache(clock);
        var store = new Store(cache) { Down = true };
        Assert.Equal(PhotoSafetyState.Default, await store.GetAsync());

        store.Down = false;
        store.Row = new(true, 0.55);
        await store.GetAsync();
        store.Down = true;
        clock.UtcNow += PhotoSafetyStore.CacheFor + TimeSpan.FromSeconds(1);
        Assert.Equal(new PhotoSafetyState(true, 0.55), await store.GetAsync());
    }

    [Fact]
    public async Task A_count_that_cannot_be_written_never_fails_the_upload()
    {
        using var cache = Cache(new FakeSystemClock());
        await new Store(cache).CountAsync(true);
    }

    [Theory]
    [InlineData(true, 0.05, true)]
    [InlineData(false, 0.95, true)]
    [InlineData(true, 0.04, false)]
    [InlineData(true, 0.96, false)]
    [InlineData(true, double.NaN, false)]
    [InlineData(null, 0.4, false)]
    [InlineData(true, null, false)]
    public async Task The_request_is_validated(bool? enabled, double? threshold, bool valid)
        => Assert.Equal(valid, (await new UpdatePhotoSafetyRequestValidator()
            .ValidateAsync(new UpdatePhotoSafetyRequest(enabled, threshold), TestContext.Current.CancellationToken)).IsValid);

    [Theory]
    [InlineData("off", "not_configured", false)]
    [InlineData("ready", "ready", true)]
    [InlineData("not_ready", "not_ready", true)]
    public void The_admin_answer_names_the_model_state_and_the_defaults(string checkState, string modelState, bool active)
    {
        var json = JsonSerializer.SerializeToElement(AdminPhotoSafetyHandlers.ToDto(null, null, checkState), Web);
        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.Equal(0.40, json.GetProperty("threshold").GetDouble());
        Assert.Equal(modelState, json.GetProperty("modelState").GetString());
        Assert.Equal(active, json.GetProperty("active").GetBoolean());
        Assert.Equal(0, json.GetProperty("checkedToday").GetInt32());
        Assert.Equal(0, json.GetProperty("refusedToday").GetInt32());
    }

    [Fact]
    public void The_admin_routes_are_admin_only_and_the_change_is_audited_in_its_transaction()
    {
        var root = CompletionCounterGuardTests.Root();
        var endpoints = File.ReadAllText(Path.Combine(root, "RentNearBy.Api", "Endpoints", "AdminPhotoSafetyEndpoints.cs"));
        Assert.Equal(2, endpoints.Split(".RequireAuthorization(\"AdminOnly\")").Length - 1);
        var src = File.ReadAllText(Path.Combine(root, "RentNearBy.Api", "Handlers", "AdminPhotoSafetyHandlers.cs"));
        int At(string s) => src.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("BeginTransactionAsync") > 0 && At("BeginTransactionAsync") < At("ExecuteSqlRawAsync(UpsertSql"));
        Assert.True(At("ExecuteSqlRawAsync(UpsertSql") < At("AdminActionLog.AuditAsync"));
        Assert.True(At("AdminActionLog.AuditAsync") < At("CommitAsync"));
        Assert.True(At("CommitAsync") < At("store.Invalidate()"));
        Assert.Equal("enabled=off threshold=0.4", AdminPhotoSafetyHandlers.AuditText(false, 0.40));
    }
}
