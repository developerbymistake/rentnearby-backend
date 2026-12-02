using System.Text;
using System.Text.Json;
using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Models;

// Trip compaction (owner order 2026-11-27, Buddy_resume/trip_compaction/SPEC.md + CONTRACT.md): 90 days after its end a
// finished outing keeps only this small summary (Trips.SummaryJson, under 2 KB); its TripPlaces rows are deleted.
// Serialized with TripJson.Options (camelCase, nulls omitted): a missing piece is simply not written.
public sealed class TripArchiveSummary
{
    public int Version { get; set; } = TripArchive.SummaryVersion;
    public string? Title { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int? DayCount { get; set; }
    public int? SpotCount { get; set; }
    public List<TripArchiveCity> Cities { get; set; } = new();
    // Null (omitted) when no taxi was booked.
    public bool? TaxiBooked { get; set; }
    // Joined members plus the owner.
    public int? MemberCount { get; set; }
    // Whole rupees (TripExpense.Amount); null (omitted) when the trip has no expense.
    public long? ExpensesTotal { get; set; }
}

public sealed class TripArchiveCity
{
    public string Name { get; set; } = string.Empty;
    public int Nights { get; set; }
    // At most TripArchive.MaxSpotsPerCity names, in day order.
    public List<string> Spots { get; set; } = new();
    // Real number of distinct places in this city, so the app can show "+N more".
    public int? SpotCount { get; set; }
    // Confirmed stay names in this city.
    public List<string> Stays { get; set; } = new();
}

// What the builder reads besides the trip row: its place names (TripPlaces, display order), booked stay enquiries, whether a
// taxi was booked, joined members, expenses.
public sealed record TripArchiveInput(
    Trip Trip, IReadOnlyList<string> PlaceNames, IReadOnlyList<TripEnquiry> BookedStays, bool TaxiBooked, int JoinedMembers, long? ExpensesTotal);

public static class TripArchive
{
    public const int SummaryVersion = 1;
    public const int MaxBytes = 2048;
    public const int MaxSpotsPerCity = 6;
    public const int MaxStaysPerCity = 3;
    public const int MaxCities = 8;
    public const int NameMax = 60;
    public const string ArchivedMessage = "This trip is archived. Only its summary is kept.";

    public static bool IsArchived(Trip trip) => trip.ArchivedAt != null;

    // Tolerant: null on empty, malformed or non-object JSON; never throws.
    public static TripArchiveSummary? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var summary = JsonSerializer.Deserialize<TripArchiveSummary>(json, TripJson.Options);
            if (summary == null) return null;
            summary.Cities = (summary.Cities ?? new List<TripArchiveCity>()).Where(c => c != null && !string.IsNullOrWhiteSpace(c.Name)).ToList();
            foreach (var c in summary.Cities)
            {
                c.Spots = (c.Spots ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Take(MaxSpotsPerCity).ToList();
                c.Stays = (c.Stays ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                c.Nights = Math.Max(0, c.Nights);
            }
            return summary;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(TripArchiveSummary summary) => JsonSerializer.Serialize(summary, TripJson.Options);

    public static int Bytes(TripArchiveSummary summary) => Encoding.UTF8.GetByteCount(Serialize(summary));

    internal static string? Cut(string? text, int max)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > max ? t[..max].TrimEnd() : t;
    }
}

// Pure: never reads anything but its input. One city per outing.
public static class TripArchiveSummaryBuilder
{
    public static TripArchiveSummary Build(TripArchiveInput input)
    {
        var trip = input.Trip;
        var spots = input.PlaceNames
            .Select(n => TripArchive.Cut(n, TripArchive.NameMax))
            .Where(n => n != null)
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var stays = input.BookedStays
            .Where(e => e != null)
            .OrderBy(e => e.CheckIn).ThenBy(e => e.CreatedAt)
            .Select(e => TripArchive.Cut(e.ListingName, TripArchive.NameMax))
            .Where(n => n != null)
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(TripArchive.MaxStaysPerCity)
            .ToList();
        var nights = trip.StartDate is { } start && trip.EndDate is { } end ? Math.Max(0, end.DayNumber - start.DayNumber) : 0;
        var cities = new List<TripArchiveCity>();
        if (TripArchive.Cut(trip.CityName, TripArchive.NameMax) is { } city)
            cities.Add(new TripArchiveCity
            {
                Name = city,
                Nights = nights,
                Spots = spots.Take(TripArchive.MaxSpotsPerCity).ToList(),
                SpotCount = spots.Count > 0 ? spots.Count : null,
                Stays = stays,
            });

        var summary = new TripArchiveSummary
        {
            Version = TripArchive.SummaryVersion,
            Title = TripArchive.Cut(trip.Title, TripTitles.MaxLength),
            StartDate = trip.StartDate,
            EndDate = trip.EndDate,
            DayCount = trip.StartDate is not null && trip.EndDate is not null ? nights + 1 : null,
            SpotCount = spots.Count > 0 ? spots.Count : null,
            Cities = cities,
            TaxiBooked = input.TaxiBooked ? true : null,
            MemberCount = 1 + Math.Max(0, input.JoinedMembers),
            ExpensesTotal = input.ExpensesTotal is > 0 ? input.ExpensesTotal : null,
        };
        Fit(summary);
        return summary;
    }

    // Keeps the summary under MaxBytes: fewer spot names first, then stay names, then the last cities.
    public static void Fit(TripArchiveSummary summary)
    {
        for (var keep = TripArchive.MaxSpotsPerCity - 1; keep >= 0 && TripArchive.Bytes(summary) > TripArchive.MaxBytes; keep--)
            foreach (var c in summary.Cities) if (c.Spots.Count > keep) c.Spots = c.Spots.Take(keep).ToList();
        for (var keep = TripArchive.MaxStaysPerCity - 1; keep >= 0 && TripArchive.Bytes(summary) > TripArchive.MaxBytes; keep--)
            foreach (var c in summary.Cities) if (c.Stays.Count > keep) c.Stays = c.Stays.Take(keep).ToList();
        while (summary.Cities.Count > 1 && TripArchive.Bytes(summary) > TripArchive.MaxBytes)
            summary.Cities.RemoveAt(summary.Cities.Count - 1);
        if (TripArchive.Bytes(summary) > TripArchive.MaxBytes) summary.Title = null;
    }
}
