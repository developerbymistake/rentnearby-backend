using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Paged;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Friends;
using RentNearBy.Tests.Owner.Be3;

namespace RentNearBy.Tests.Users;

// The paged lists through their handlers over in-memory sources that follow the repository contract: 45 rows walk to the
// end with no repeat, equal sort keys across a page edge, a bad or foreign cursor = 400.
public class PagedListHandlerTests
{
    public class Proxy : DispatchProxy
    {
        public Func<string, object?[], object?> Handler = null!;

        protected override object? Invoke(MethodInfo? m, object?[]? a) => Handler(m!.Name, a ?? []);

        public static T Of<T>(Func<string, object?[], object?> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, Proxy>();
            ((Proxy)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    private static readonly Guid Me = Guid.NewGuid();
    private static readonly DateTime T0 = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

    private static ClaimsPrincipal Caller(Guid id)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "test"));

    private static DefaultHttpContext Http() => new() { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };

    private static (int Status, JsonElement Data) Read(IResult result)
    {
        var status = ((IStatusCodeHttpResult)result).StatusCode ?? 200;
        var root = JsonSerializer.SerializeToElement(result.GetType().GetProperty("Value")!.GetValue(result));
        return (status, root.TryGetProperty("Data", out var d) ? d : default);
    }

    private static JsonElement Prop(JsonElement e, string name)
        => e.EnumerateObject().Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static List<Guid> Ids(JsonElement data) => Prop(data, "items").EnumerateArray().Select(i => Prop(i, "id").GetGuid()).ToList();

    // Absent or null = the last page.
    private static string? Next(JsonElement data)
        => data.EnumerateObject()
            .Where(p => string.Equals(p.Name, "nextCursor", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value.GetString())
            .SingleOrDefault();

    private static async Task<List<Guid>> WalkAsync(Func<string?, Task<IResult>> page, int expectedPages)
    {
        var all = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (status, data) = Read(await page(cursor));
            Assert.Equal(200, status);
            Assert.True(Ids(data).Count <= ListPaging.PageSize);
            all.AddRange(Ids(data));
            cursor = Next(data);
            pages++;
        } while (cursor != null && pages < 20);
        Assert.Equal(expectedPages, pages);
        return all;
    }

    // ---- reports (lists 7 and 8) ----

    // Three reports share every timestamp, so the page edges fall inside equal keys.
    private static List<ListingReport> Reports(int n)
        => Enumerable.Range(0, n)
            .Select(i => new ListingReport { Id = Guid.NewGuid(), CreatedAt = T0.AddMinutes(i / 3), ListingType = ListingKinds.Stay })
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .ToList();

    private static List<ListingReport> After(List<ListingReport> rows, DateTime? at, Guid? id, int take)
        => rows.Where(r => at == null || r.CreatedAt < at || (r.CreatedAt == at && r.Id.CompareTo(id!.Value) < 0)).Take(take).ToList();

    private static IUnitOfWork ReportUow(List<ListingReport> rows)
    {
        var repo = Proxy.Of<IListingReportRepository>((name, a) => name switch
        {
            nameof(IListingReportRepository.GetForReporterAfterAsync) =>
                Task.FromResult(After(rows, (DateTime?)a[1], (Guid?)a[2], (int)a[3]!)),
            nameof(IListingReportRepository.GetPagedForReporterAsync) => Task.FromResult(new PagedResult<ListingReport>
            {
                Items = rows.Skip(((int)a[1]! - 1) * (int)a[2]!).Take((int)a[2]!).ToList(),
                HasMore = (int)a[1]! * (int)a[2]! < rows.Count,
            }),
            _ => throw new NotSupportedException(name),
        });
        return Proxy.Of<IUnitOfWork>((name, _) => name == "get_ListingReports" ? repo : throw new NotSupportedException(name));
    }

    [Fact]
    public async Task My_reports_walk_45_rows_without_repeat()
    {
        var rows = Reports(45);
        var uow = ReportUow(rows);
        var limiter = new CountingLimiter();
        var all = await WalkAsync(c => UsersHandlers.GetMyReports(Caller(Me), uow, limiter, Http(), c), 3);
        Assert.Equal(rows.Select(r => r.Id), all);
        // The first page is free; the two cursor reads are counted.
        Assert.Equal(2, limiter.Held(ListPaging.ReadKey("reports", Me)));
    }

    [Fact]
    public async Task Report_page_size_is_capped_at_20_and_the_old_page_call_still_answers()
    {
        var rows = Reports(45);
        var uow = ReportUow(rows);
        var (_, first) = Read(await UsersHandlers.GetMyReports(Caller(Me), uow, new CountingLimiter(), Http(), null, 1, 50));
        Assert.Equal(20, Ids(first).Count);
        Assert.True(Prop(first, "hasMore").GetBoolean());
        var (_, third) = Read(await UsersHandlers.GetMyReports(Caller(Me), uow, new CountingLimiter(), Http(), null, 3, 20));
        Assert.Equal(rows.Skip(40).Select(r => r.Id), Ids(third));
        Assert.False(Prop(third, "hasMore").GetBoolean());
    }

    [Fact]
    public async Task A_bad_or_foreign_report_cursor_is_400_and_reads_are_limited()
    {
        var uow = ReportUow(Reports(45));
        var (_, first) = Read(await UsersHandlers.GetMyReports(Caller(Me), uow, new CountingLimiter(), Http()));
        var cursor = Next(first)!;
        Assert.Equal(400, Read(await UsersHandlers.GetMyReports(Caller(Me), uow, new CountingLimiter(), Http(), "nonsense")).Status);
        // Another user's list is another scope.
        Assert.Equal(400, Read(await UsersHandlers.GetMyReports(Caller(Guid.NewGuid()), uow, new CountingLimiter(), Http(), cursor)).Status);

        var limiter = new CountingLimiter();
        for (var i = 0; i < ListPaging.ReadsPerMinute; i++)
            Assert.Equal(200, Read(await UsersHandlers.GetMyReports(Caller(Me), uow, limiter, Http(), cursor)).Status);
        Assert.Equal(429, ((IStatusCodeHttpResult)await UsersHandlers.GetMyReports(Caller(Me), uow, limiter, Http(), cursor)).StatusCode);
    }

    // ---- plan history (list 9) ----

    [Fact]
    public async Task Plan_history_walks_45_rows_without_repeat()
    {
        var rows = Enumerable.Range(0, 45)
            .Select(i => new PlanPurchase { Id = Guid.NewGuid(), UserId = Me, PlanNameSnapshot = "Plus", CreatedAt = T0.AddMinutes(i / 3) })
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .ToList();
        var repo = Proxy.Of<IPlanPurchaseRepository>((name, a) => name == nameof(IPlanPurchaseRepository.GetHistoryAfterAsync)
            ? Task.FromResult(rows
                .Where(r => a[1] is not DateTime at || r.CreatedAt < at || (r.CreatedAt == at && r.Id.CompareTo((Guid)a[2]!) < 0))
                .Take((int)a[3]!).ToList())
            : throw new NotSupportedException(name));
        var uow = Proxy.Of<IUnitOfWork>((name, _) => name == "get_PlanPurchases" ? repo : throw new NotSupportedException(name));
        var service = new PlanPurchaseService(null!, uow, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);

        var all = await WalkAsync(c => ListPageHandlers.PlanHistory(Caller(Me), service, new CountingLimiter(), Http(), c), 3);

        Assert.Equal(rows.Select(r => r.Id), all);
        Assert.Equal(400, Read(await ListPageHandlers.PlanHistory(Caller(Me), service, new CountingLimiter(), Http(), "x")).Status);
    }

    // ---- my jobs (list 12) ----

    [Fact]
    public async Task My_jobs_walk_the_three_statuses_and_the_counts_do_not_depend_on_the_page()
    {
        var order = StayJobRepository.OwnerListOrder;
        // 5 active, 15 inactive, 25 closed: both page edges and a status edge fall inside a page.
        var jobs = Enumerable.Range(0, 45)
            .Select(i => new StayJobOwnerDto
            {
                Id = Guid.NewGuid(), Title = $"Job {i}", CreatedAt = T0.AddMinutes(i / 3),
                Status = i < 5 ? order[0] : i < 20 ? order[1] : order[2],
            })
            .OrderBy(j => Array.IndexOf(order, j.Status)).ThenByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id)
            .ToList();
        var repo = Proxy.Of<IStayJobRepository>((name, a) =>
        {
            if (name == nameof(IStayJobRepository.CountActiveByUserAsync)) return Task.FromResult(5);
            if (name != nameof(IStayJobRepository.GetOwnerPageAsync)) throw new NotSupportedException(name);
            var rank = (int?)a[1];
            var at = (DateTime?)a[2];
            var id = (Guid?)a[3];
            return Task.FromResult(jobs.Where(j =>
            {
                if (rank == null) return true;
                var r = Array.IndexOf(order, j.Status);
                return r > rank || (r == rank && (j.CreatedAt < at || (j.CreatedAt == at && j.Id.CompareTo(id!.Value) < 0)));
            }).Take((int)a[4]!).ToList());
        });
        var stays = Proxy.Of<IStayListingRepository>((name, _) => name == nameof(IStayListingRepository.GetStatusByUserAsync)
            ? Task.FromResult<string?>(StayStatuses.Approved)
            : throw new NotSupportedException(name));
        var uow = Proxy.Of<IUnitOfWork>((name, _) => name switch
        {
            "get_StayJobs" => repo,
            "get_Stays" => stays,
            _ => throw new NotSupportedException(name),
        });
        var limits = Be3Kit.Free(ListingKinds.Stay);
        var entitlements = Proxy.Of<IPlanEntitlementService>((name, _) => name == nameof(IPlanEntitlementService.GetLimitsAsync)
            ? Task.FromResult(limits)
            : throw new NotSupportedException(name));

        var all = await WalkAsync(async c =>
        {
            var result = await StayJobHandlers.GetMine(Caller(Me), uow, entitlements, new CountingLimiter(), Http(), c);
            var (_, data) = Read(result);
            Assert.Equal(5, Prop(data, "activeCount").GetInt32());
            Assert.Equal(5 > limits.JobsPosts, Prop(data, "overCap").GetBoolean());
            return result;
        }, 3);

        Assert.Equal(jobs.Select(j => j.Id), all);
    }

    // ---- stay map View list (list 10) ----

    [Fact]
    public async Task The_stay_view_list_walks_every_stay_in_band_rank_distance_order()
    {
        // Equal distances and equal ranks, paid ranks above and below zero, more than one 5 km band.
        var rows = Enumerable.Range(0, 45)
            .Select(i => new StayListPosition(i / 15, (short)(i % 3 - 1), i / 15 * 5_000_000L + i % 4, Guid.NewGuid()))
            .OrderBy(p => p.Band).ThenByDescending(p => p.Rank).ThenBy(p => p.Millimetres).ThenBy(p => p.Id)
            .ToList();
        var repo = Proxy.Of<IStayListingRepository>((name, a) =>
        {
            if (name != nameof(IStayListingRepository.GetNearbyListPageAsync)) throw new NotSupportedException(name);
            var after = (StayListPosition?)a[6];
            var start = after == null ? 0 : rows.IndexOf(after) + 1;
            // The cursor must carry the exact position of a row that exists.
            Assert.True(after == null || start > 0);
            IReadOnlyList<StayListRow> page = rows.Skip(start).Take((int)a[5]!)
                .Select(p => new StayListRow(new StayNearbyDto { Id = p.Id, OwnerPhone = "9000000000" }, p))
                .ToList();
            return Task.FromResult(page);
        });
        var uow = Proxy.Of<IUnitOfWork>((name, _) => name == "get_Stays" ? repo : throw new NotSupportedException(name));
        var sp = new ServiceCollection().BuildServiceProvider();
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Task<IResult> Page(string? cursor, double radius = 20) => ListPageHandlers.StayNearbyList(
            29.39, 79.45, radius, null, null, uow, anonymous, sp, new CountingLimiter(), Http(), cursor);

        var all = await WalkAsync(c => Page(c), 3);

        Assert.Equal(rows.Select(p => p.Id), all);
        var (_, first) = Read(await Page(null));
        Assert.All(Prop(first, "items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Null, Prop(i, "ownerPhone").ValueKind));
        // Another radius is another list.
        Assert.Equal(400, Read(await Page(Next(first), 30)).Status);
        Assert.Equal(400, Read(await Page(null, 51)).Status);
    }

    [Fact]
    public void The_stay_list_key_statement_is_keyset_over_the_nearby_filter()
    {
        var sql = StayListingRepository.NearbyListKeySql(after: true);
        Assert.Contains("ST_DWithin", sql);
        Assert.Contains("(k.\"Band\", -(k.\"PriorityRank\"::int4), k.\"Mm\", k.\"Id\") >", sql);
        Assert.Contains("ORDER BY k.\"Band\", k.\"PriorityRank\" DESC, k.\"Mm\", k.\"Id\"", sql);
        Assert.DoesNotContain("OFFSET", sql);
        Assert.DoesNotContain("@cBand", StayListingRepository.NearbyListKeySql(after: false));
    }
}
