using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.TripCompaction;

// Trip compaction, read and refusal side (CONTRACT.md): an archived trip is read from SummaryJson (the Trips row has no plan
// column any more; compaction writes only SummaryJson, ArchivedAt and UpdatedAt), and a move on it answers 409 TripArchived.
public class TripArchiveReadTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateOnly Start = new(2026, 5, 10);

    private static readonly TripArchiveSummary Kept = new()
    {
        Title = "Nainital & Mukteshwar", StartDate = Start, EndDate = Start.AddDays(3), DayCount = 4, SpotCount = 9,
        Cities =
        [
            new TripArchiveCity { Name = "Nainital", Nights = 2, Spots = ["Naini Lake", "Snow View Point"], SpotCount = 5, Stays = ["Lake Inn"] },
            new TripArchiveCity { Name = "Mukteshwar", Nights = 1, Spots = ["Chauli ki Jali"], SpotCount = 1 },
        ],
        TaxiBooked = true, MemberCount = 3, ExpensesTotal = 12450,
    };

    private static (int Status, string? Type) Error(IResult? r)
    {
        Assert.NotNull(r);
        var status = ((IStatusCodeHttpResult)r!).StatusCode ?? 200;
        var type = (((IValueHttpResult)r).Value as ApiResponse<object>)?.Error?.Type;
        return (status, type);
    }







}
