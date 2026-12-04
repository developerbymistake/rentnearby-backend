using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Infrastructure.Services.People;

namespace RentNearBy.Tests.People;

// The in-memory side of the paged people lists: the order keys, the distance order and the card refill. No database.
public class PeoplePagingTests
{
    private static readonly DateOnly Today = new(2026, 12, 4);
    private static readonly Comparer<Guid> ById = Comparer<Guid>.Create(TripExpenseEngine.CompareIds);

    private static List<T> Walk<T>(IReadOnlyList<T> list, Func<T, (long, long, Guid)> key, Func<T, ListPaging.Position, bool> isAfter)
    {
        var seen = new List<T>();
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            Assert.True(ListPaging.TryParse(cursor, "walk", out var after));
            var answer = ListPaging.ByKey(list, 20, after, "walk", key, isAfter);
            seen.AddRange(answer.Items);
            cursor = answer.NextCursor;
            if (cursor is null) break;
        }
        return seen;
    }

    // 45 people, many on one day (so a day crosses a page edge), some never active (last).
    [Fact]
    public void The_active_order_walks_45_people_to_the_end_without_a_repeat()
    {
        var list = Enumerable.Range(0, 45)
            .Select(i => new PeopleReader.GoingRank { UserId = Guid.NewGuid(), LastActiveDate = i < 30 ? Today.AddDays(-(i / 25)) : null })
            .OrderByDescending(r => r.LastActiveDate?.DayNumber ?? 0).ThenBy(r => r.UserId, ById)
            .ToList();
        Assert.Equal(list.Select(r => r.UserId), Walk(list, PeopleReader.ActiveKeyOf, PeopleReader.ActiveIsAfter).Select(r => r.UserId));
    }

    [Fact]
    public void The_near_order_walks_equal_days_and_equal_times_without_a_repeat()
    {
        var at = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc);
        var list = Enumerable.Range(0, 45)
            .Select(i => new PeopleReader.NearRank
            {
                UserId = Guid.NewGuid(), LastActiveDate = i % 5 == 0 ? null : Today.AddDays(-(i % 2)), LastDistrictAt = at.AddMinutes(-(i % 3)),
            })
            .OrderByDescending(r => r.LastActiveDate?.DayNumber ?? 0).ThenByDescending(r => r.LastDistrictAt).ThenBy(r => r.UserId, ById)
            .ToList();
        Assert.Equal(list.Select(r => r.UserId), Walk(list, PeopleReader.NearKeyOf, PeopleReader.NearIsAfter).Select(r => r.UserId));
    }

    [Fact]
    public void Distance_puts_the_own_city_first_and_unknown_cities_last_keeping_the_activity_order_inside_each()
    {
        var home = new TripCityInfo { CityKey = 1, Latitude = 29.38, Longitude = 79.45 };
        var near = new TripCityInfo { CityKey = 2, Latitude = 29.60, Longitude = 79.66 };
        var far = new TripCityInfo { CityKey = 3, Latitude = 32.24, Longitude = 77.19 };
        var rows = new long?[] { 3, null, 2, 99, 1, 3, 1 }
            .Select(city => new PeopleReader.GoingRank { UserId = Guid.NewGuid(), EventCityKey = city }).ToList();
        var ordered = PeopleReader.ByDistance(rows, home, [home, near, far]);
        Assert.Equal(new[] { 4, 6, 2, 0, 5, 1, 3 }.Select(i => rows[i].UserId), ordered.Select(r => r.UserId));
    }

    private static async Task<(List<Guid> Cards, int Used, List<int> Reads)> FillAsync(IReadOnlyList<Guid> window, Func<Guid, bool> shown)
    {
        var reads = new List<int>();
        var (cards, used) = await PeopleReader.FillAsync(window, 20, id => id, ids =>
        {
            reads.Add(ids.Length);
            return Task.FromResult(ids.Where(shown).ToDictionary(i => i));
        });
        return (cards, used, reads);
    }

    private static List<Guid> Ids(int n) => Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();

    [Fact]
    public async Task A_page_with_nobody_dropped_is_one_card_read()
    {
        var window = Ids(60);
        var page = await FillAsync(window, _ => true);
        Assert.Equal(window.Take(20), page.Cards);
        Assert.Equal(20, page.Used);
        Assert.Equal([20], page.Reads);
    }

    [Fact]
    public async Task Dropped_people_are_consumed_and_refilled_from_the_next_slice_in_order()
    {
        var window = Ids(60);
        var page = await FillAsync(window, id => id != window[1] && id != window[5]);
        Assert.Equal(window.Take(22).Where(id => id != window[1] && id != window[5]), page.Cards);
        Assert.Equal(22, page.Used);
        Assert.Equal(2, page.Reads.Count);
    }

    // A short or empty page still moves forward, so the next cursor never repeats it.
    [Fact]
    public async Task After_three_card_reads_the_page_is_short_and_everything_read_is_consumed()
    {
        var window = Ids(60);
        var page = await FillAsync(window, _ => false);
        Assert.Empty(page.Cards);
        Assert.Equal(60, page.Used);
        Assert.Equal(PeopleReader.CardReads, page.Reads.Count);
    }

    [Fact]
    public async Task A_short_window_and_an_empty_window()
    {
        var short_ = await FillAsync(Ids(7), _ => true);
        Assert.Equal((7, 7), (short_.Cards.Count, short_.Used));
        var none = await FillAsync([], _ => true);
        Assert.Equal(0, none.Used);
        Assert.Empty(none.Reads);
    }
}
