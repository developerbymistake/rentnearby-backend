using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services;

// Singleton. Reads the packs through ITripMapPackService (memory, Redis, then Atlas), so a build costs no database and, when
// the packs are cached, no Atlas call. A pack is {cats: [..], fields: [..], s: [[..]]}: a row is positional, its columns are
// found by name in fields, and "cat" is an index into cats.
public sealed class TripPlaceIndexService(
    ITripMapPackService packs, ILogger<TripPlaceIndexService> logger, TimeProvider? clock = null) : ITripPlaceIndexService
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(45);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private TripPlaceIndex? _built;
    private string? _failedVersion;
    private long _failedAt;
    private string? _buildingVersion;
    private Task<TripPlaceIndex?>? _building;

    public Task<TripPlaceIndex?> GetAsync(string version, IReadOnlyList<TripMapPackInfo> list, CancellationToken ct = default)
    {
        Task<TripPlaceIndex?> flight;
        lock (_gate)
        {
            if (_built is { } built && built.Version == version) return Task.FromResult<TripPlaceIndex?>(built);
            if (_failedVersion == version && _clock.GetElapsedTime(_failedAt) < RetryAfter)
                return Task.FromResult(_built);
            if (_building is null || _building.IsCompleted || _buildingVersion != version)
            {
                _buildingVersion = version;
                // Task.Run: the build never starts inside the lock and is not cancelled by the request that started it.
                _building = Task.Run(() => BuildAsync(version, list));
            }
            flight = _building;
        }
        return flight.WaitAsync(ct);
    }

    private async Task<TripPlaceIndex?> BuildAsync(string version, IReadOnlyList<TripMapPackInfo> list)
    {
        try
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            using (var json = new Utf8JsonWriter(gzip))
            {
                json.WriteStartObject();
                json.WriteString("version", version);
                json.WriteStartArray("spots");
                foreach (var info in list)
                {
                    if (info.Count <= 0) continue;
                    var (pack, _) = await packs.GetAsync(info.StateId, info.Version);
                    if (pack is null)
                    {
                        logger.LogWarning("placeindex.pack_missing {StateId}", info.StateId);
                        return Failed(version);
                    }
                    WriteSpots(json, TripMapPackService.Gunzip(pack.Gzip));
                    json.Flush();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            var index = new TripPlaceIndex(version, output.ToArray());
            lock (_gate)
            {
                _built = index;
                _failedVersion = null;
            }
            return index;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "placeindex.build_failed");
            return Failed(version);
        }
    }

    private TripPlaceIndex? Failed(string version)
    {
        lock (_gate)
        {
            _failedVersion = version;
            _failedAt = _clock.GetTimestamp();
            return _built;
        }
    }

    // One [name, cityKey, category, spotId] per row (old apps read the first three; no id = three). A row without a name or a city is left out; an unknown category is empty text.
    // A pack without the named columns throws, so the build fails as a whole.
    internal static void WriteSpots(Utf8JsonWriter json, byte[] raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var fields = root.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).ToList();
        int name = fields.IndexOf("name"), city = fields.IndexOf("cityKey"), cat = fields.IndexOf("cat");
        if (name < 0 || city < 0 || cat < 0) throw new InvalidDataException("Map pack without name, cityKey or cat.");
        var cats = root.GetProperty("cats").EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToList();
        var id = fields.IndexOf("id");
        var width = Math.Max(name, Math.Max(city, cat)) + 1;
        foreach (var row in root.GetProperty("s").EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < width) continue;
            var label = row[name].ValueKind == JsonValueKind.String ? row[name].GetString() : null;
            if (string.IsNullOrWhiteSpace(label)) continue;
            if (row[city].ValueKind != JsonValueKind.Number || !row[city].TryGetInt64(out var cityKey) || cityKey <= 0) continue;
            var category = row[cat].ValueKind == JsonValueKind.Number && row[cat].TryGetInt32(out var at) && at >= 0 && at < cats.Count
                ? cats[at]
                : string.Empty;
            json.WriteStartArray();
            json.WriteStringValue(label);
            json.WriteNumberValue(cityKey);
            json.WriteStringValue(category);
            if (id >= 0 && id < row.GetArrayLength() && row[id].ValueKind == JsonValueKind.String) json.WriteStringValue(row[id].GetString());
            json.WriteEndArray();
        }
    }
}

// Best effort at start-up: pulls the current packs into the pack cache, so the first search after a deploy does not wait on
// Atlas (the index itself is a cheap in-memory build of them). Never holds the start back and never fails it.
public sealed class TripPlaceIndexWarmup(ITripMapPackService packs, ILogger<TripPlaceIndexWarmup> logger) : BackgroundService
{
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(Budget);
        try
        {
            foreach (var info in await packs.ListAsync(budget.Token))
            {
                budget.Token.ThrowIfCancellationRequested();
                await packs.GetAsync(info.StateId, info.Version, budget.Token);
            }
        }
        catch (Exception ex)
        {
            if (!stoppingToken.IsCancellationRequested) logger.LogWarning(ex, "placeindex.warmup_incomplete");
        }
    }
}
