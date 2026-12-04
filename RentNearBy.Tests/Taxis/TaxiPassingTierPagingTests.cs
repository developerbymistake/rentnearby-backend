using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Tests.Nearby;

namespace RentNearBy.Tests.Taxis;

// The passing tier pages over every driver of the stretch, not the ways search's top list.
public class TaxiPassingTierPagingTests
{
    private static List<WayDriverDto> Drivers(int n)
        => Enumerable.Range(0, n).Select(i => new WayDriverDto
        {
            TaxiId = Guid.NewGuid(), DriverName = $"D{i}", VehicleCategory = "Sedan", FromName = "A", ToName = "B", ListedFare = 1000 + i % 3,
        }).ToList();

    private static TaxiRouteFeedArgs Args(string? tier, string? token, bool cheapest = false)
        => new(29.2, 79.5, 29.4, 79.4, null, 5, tier, token, null, cheapest);

    private static Task<TaxiRouteFeedDto> Run(
        TaxiRouteFeedArgs args, List<WayDriverDto> all, List<NearbyFilter>? filters = null, TaxiBusyIds? busy = null)
        => TaxiFeedComposer.RouteAsync(
            args,
            (_, _) => Task.FromResult<(IReadOnlyList<TaxiBrowseDto>, bool)>(([], false)),
            () => Task.FromResult<TaxiWaysResultDto?>(new TaxiWaysResultDto { AllTheWay = all.Take(10).ToList() }),
            new FakeNearbyQuery([]), new FakeNearbyContext(), _ => Task.FromResult(new Dictionary<Guid, TaxiFeedItemDto>()),
            busy: busy, allTheWay: () => Task.FromResult<IReadOnlyList<WayDriverDto>?>(all));

    private static TaxiTierDto Passing(TaxiRouteFeedDto dto) => dto.Tiers.Single(t => t.Key == TaxiTierKeys.Passing);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forty_five_drivers_walk_to_the_end_without_repeat(bool cheapest)
    {
        var all = Drivers(45);
        var seen = new List<Guid>();
        var tier = Passing(await Run(Args(null, null, cheapest), all));
        seen.AddRange(tier.Items.Select(i => i.Id));
        Assert.Equal(ListPaging.PageSize, tier.Items.Count);
        var pages = 1;
        while (tier.HasMore && pages < 10)
        {
            tier = Passing(await Run(Args(TaxiTierKeys.Passing, tier.NextToken, cheapest), all));
            seen.AddRange(tier.Items.Select(i => i.Id));
            pages++;
        }
        Assert.Equal(3, pages);
        Assert.Null(tier.NextToken);
        Assert.Equal(45, seen.Distinct().Count());
        Assert.Equal(45, seen.Count);
    }

    [Fact]
    public async Task Busy_drivers_leave_the_whole_list_before_the_page_is_cut()
    {
        var all = Drivers(45);
        var off = all.Take(30).Select(d => d.TaxiId).ToHashSet();
        var tier = Passing(await Run(Args(null, null), all, busy: _ => Task.FromResult<IReadOnlySet<Guid>>(off)));
        Assert.Equal(all.Skip(30).Select(d => d.TaxiId), tier.Items.Select(i => i.Id));
        Assert.False(tier.HasMore);
    }

    [Fact]
    public void A_token_belongs_to_one_stretch_filter_and_sort()
    {
        var token = KeysetCursor.SignList(TaxiFeedComposer.PassingScope(Args(null, null)), 19, 0, Guid.NewGuid(), 2);
        Assert.True(ListPaging.TryParse(token, TaxiFeedComposer.PassingScope(Args(TaxiTierKeys.Passing, token)), out _));
        Assert.False(ListPaging.TryParse(token, TaxiFeedComposer.PassingScope(Args(TaxiTierKeys.Passing, token, cheapest: true)), out _));
        Assert.False(ListPaging.TryParse("p2", TaxiFeedComposer.PassingScope(Args(TaxiTierKeys.Passing, "p2")), out _));
    }
}
