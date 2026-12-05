using System.Globalization;
using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Paged;

// Page routes of the lists that had none (PLAN_PAGING.md lists 9, 10, 13) and the shared parts of the paged lists:
// 20 per page, a signed cursor (bad or foreign = 400) and the cursor-read limit.
public static class ListPageHandlers
{
    private static readonly TimeSpan ReadWindow = TimeSpan.FromMinutes(1);

    internal static IResult BadCursor() => BadRequestResponse("Invalid cursor");

    // One permit per cursor read of one list by one user; null = allowed.
    internal static async Task<IResult?> ReadLimitedAsync(IRateLimitService limiter, HttpContext http, string kind, Guid userId)
    {
        var rl = await limiter.CheckAsync(ListPaging.ReadKey(kind, userId), ListPaging.ReadsPerMinute, ReadWindow);
        if (rl.IsAllowed) return null;
        http.Response.Headers["Retry-After"] =
            ((int)(rl.RetryAfter ?? ReadWindow).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return TooManyRequestsResponse(http);
    }

    // A time carried in a signed cursor as UTC ticks.
    internal static DateTime? TimeOf(long? ticks) => ticks is { } t ? new DateTime(t, DateTimeKind.Utc) : null;

    // Reports of one stay, one taxi or one reporter, newest first: {items, hasMore, nextCursor}. page > 1 without a cursor
    // is the old offset call of installed builds.
    internal static async Task<IResult> ReportsAsync(
        string list, Guid userId, IRateLimitService limiter, HttpContext http, string? cursor, int page, int pageSize,
        Func<int, int, Task<PagedResult<ListingReport>>> byPage,
        Func<DateTime?, Guid?, int, Task<List<ListingReport>>> byKey)
    {
        var size = ListPaging.Size(pageSize);
        if (string.IsNullOrEmpty(cursor) && page > 1)
        {
            var old = await byPage(page, size);
            return OkResponse(new { items = old.Items.Select(ToReport).ToList(), hasMore = old.HasMore, nextCursor = (string?)null });
        }

        if (!ListPaging.TryParse(cursor, list, out var after)) return BadCursor();
        if (after != null && await ReadLimitedAsync(limiter, http, "reports", userId) is { } limited) return limited;
        var rows = await byKey(TimeOf(after?.Minor), after?.Id, size + 1);
        var result = ListPaging.FromQuery(rows, size, after, list, r => (0L, r.CreatedAt.Ticks, r.Id), ToReport);
        return OkResponse(new { items = result.Items, hasMore = result.NextCursor != null, nextCursor = result.NextCursor });
    }

    private static ListingReportDto ToReport(ListingReport r) => new()
    {
        Id = r.Id,
        ListingId = r.ListingId,
        ListingType = r.ListingType,
        ReasonName = r.Reason?.Name ?? "",
        Details = r.Details,
        Status = r.Status,
        ResolutionAction = r.ResolutionAction,
        CreatedAt = r.CreatedAt,
        ResolvedAt = r.ResolvedAt,
    };

    // GET /plans/purchases/history?cursor
    public static async Task<IResult> PlanHistory(
        ClaimsPrincipal principal, IPlanPurchaseService purchases, IRateLimitService limiter, HttpContext http, string? cursor = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        var list = $"plan-history:{userId}";
        if (!ListPaging.TryParse(cursor, list, out var after)) return BadCursor();
        if (await ReadLimitedAsync(limiter, http, "plan-history", userId) is { } limited) return limited;
        return OkResponse(await purchases.GetHistoryPageAsync(userId, list, after));
    }

    // GET /stays/nearby/list: the View list of the stay map when the pins are capped. Every stay of the radius, 20 per page,
    // same validation, party and date params, redaction and thumbs as /stays/nearby.
    public static async Task<IResult> StayNearbyList(
        double? latitude, double? longitude, double? radius, Guid? districtId, Guid? stayTypeId,
        IUnitOfWork unitOfWork, ClaimsPrincipal principal, IServiceProvider sp, IRateLimitService rateLimiter, HttpContext httpContext,
        string? cursor = null, int? guests = null, bool? groundFloor = null, int? rooms = null, int? nights = null,
        DateOnly? checkIn = null)
    {
        if (StayHandlers.PartyError(guests, rooms, nights) is { } partyError) return partyError;
        if (StayHandlers.CheckInError(checkIn) is { } dateError) return dateError;
        if (radius is not { } radiusKm || radiusKm < 1 || radiusKm > 50)
            return BadRequestResponse("Radius must be between 1 and 50 km");
        if (latitude is not (>= -90 and <= 90) || longitude is not (>= -180 and <= 180))
            return BadRequestResponse("Invalid coordinates");
        var lat = latitude.Value;
        var lng = longitude.Value;

        var list = StayListScope(lat, lng, radiusKm, districtId, stayTypeId, guests, rooms, nights, checkIn, groundFloor == true);
        if (!ListPaging.TryParse(cursor, list, out var after)) return BadCursor();
        if (await StayHandlers.RateLimited(rateLimiter, httpContext, "stays:nearby-list:ip", StayHandlers.NearbyRateLimitMax) is { } limited)
            return limited;

        var rows = await unitOfWork.Stays.GetNearbyListPageAsync(
            lat, lng, radiusKm, districtId, stayTypeId, ListPaging.PageSize + 1, StayPosition(after));
        // A stay that left between the two reads has no item; its position is still consumed.
        var page = ListPaging.FromQuery(rows, ListPaging.PageSize, after, list,
            r => (StayMajor(r.Position), r.Position.Millimetres, r.Position.Id), r => r.Item);

        var items = page.Items.OfType<StayNearbyDto>().ToList();
        items = StayNearbyRooms.Apply(items, guests, groundFloor == true, rooms, nights ?? 1);
        items = StayHandlers.Dated(sp.GetService<RentNearBy.Core.Interfaces.Owner.IStayDatedPricing>(), items, checkIn, nights, guests,
            rooms, groundFloor);
        if (principal.Identity?.IsAuthenticated != true) StayHandlers.RedactForAnonymous(items);
        return OkResponse(new PageDto<StayNearbyDto> { Items = StayGeoRefine.WithMapThumbs(items), NextCursor = page.NextCursor });
    }

    private static string StayListScope(
        double lat, double lng, double radius, Guid? districtId, Guid? stayTypeId, int? guests, int? rooms, int? nights,
        DateOnly? checkIn, bool groundFloor)
        => string.Create(CultureInfo.InvariantCulture,
            $"stays:list:{lat:R}:{lng:R}:{radius:R}:{districtId:N}:{stayTypeId:N}:{guests}:{rooms}:{nights}:{checkIn:yyyyMMdd}:{groundFloor}");

    // The cursor of the stay list: major = band and paid rank, minor = distance in millimetres.
    internal static long StayMajor(StayListPosition p) => p.Band * 65536L + (short.MaxValue - p.Rank);

    internal static StayListPosition? StayPosition(ListPaging.Position? after)
        => after == null
            ? null
            : new StayListPosition(
                (int)(after.Major / 65536), (short)(short.MaxValue - after.Major % 65536), after.Minor, after.Id);

    // GET /trips/{tripId}/expenses/{expenseId}/history?cursor
    public static async Task<IResult> ExpenseHistory(
        Guid tripId, Guid expenseId, ClaimsPrincipal principal, TripExpenseReader reader, IRateLimitService limiter, HttpContext http,
        CancellationToken ct, string? cursor = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var me)) return UnauthorizedResponse();
        var list = TripExpenseReader.HistoryScope(tripId, expenseId);
        if (!ListPaging.TryParse(cursor, list, out var after)) return BadCursor();
        if (await ReadLimitedAsync(limiter, http, "expense-history", me) is { } limited) return limited;
        return Money(await reader.HistoryAsync(tripId, expenseId, me, after, ct));
    }

    // GET /trips/{tripId}/payments/earlier?cursor
    public static async Task<IResult> PaymentsEarlier(
        Guid tripId, ClaimsPrincipal principal, TripBalanceReader reader, IRateLimitService limiter, HttpContext http,
        CancellationToken ct, string? cursor = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var me)) return UnauthorizedResponse();
        var list = TripBalanceReader.EarlierScope(tripId);
        if (!ListPaging.TryParse(cursor, list, out var after)) return BadCursor();
        if (await ReadLimitedAsync(limiter, http, "payments", me) is { } limited) return limited;
        return Money(await reader.EarlierAsync(tripId, me, after, ct));
    }

    private static IResult Money<T>(ExpenseResult<T> result)
    {
        if (result.IsOk) return OkResponse(result.Value);
        return result.Error == BuddyErrorTypes.TripNotFound ? BuddyHttp.TripNotFound() : BuddyHttp.Error(result.Error!, result.ErrorData);
    }
}
