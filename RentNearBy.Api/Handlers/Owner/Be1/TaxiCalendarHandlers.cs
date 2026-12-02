using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using RentNearBy.Core.DTOs.Owner;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Owner.Be1;
using StackExchange.Redis;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Owner.Be1;

// Taxi Driver calendar C1 to C11 under /api/v1/taxis/me/calendar (contract 2.1). Not tab-gated: the driver's own trips and notes
// stay usable while the public Taxi tab is off. Thin: caller, rate limit, owner context, service, mapping.
// I-25: a manual trip hides the taxi on its day (unless KeepVisible), so create, edit and delete bump taxis:avail:gen like a day-off save.
public static class TaxiCalendarHandlers
{
    private const string Kind = ListingKinds.Taxi;

    public static async Task<IResult> Month(
        DateOnly? from, DateOnly? to, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var start = from ?? ctx.Window.MonthFrom;
        var end = to ?? (from is { } f ? f : new DateOnly(ctx.Today.Year, ctx.Today.Month, 1).AddMonths(1).AddDays(-1));
        var result = await reader.MonthAsync(ctx, start, end, ct);
        if (!result.Ok) return OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
        var m = result.Value!;
        return OkResponse(new TaxiCalendarMonthDto(
            TaxiCalendarEntryDto.From(m.Entries),
            m.Festivals.Select(x => new CalendarFestivalDto(x.Id, x.Name, x.DateFrom, x.DateTo)).ToList(),
            m.Meters, m.Window, m.HiddenCount, m.Reminder, m.SummaryAllowed, m.PaymentEnabled, m.Today));
    }

    public static async Task<IResult> Upcoming(
        string? cursor, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (!OwnerHttp.TryDateCursor(cursor, out var key)) return OwnerHttp.BadCursor();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var page = await reader.UpcomingAsync(ctx, key, ct);
        return OkResponse(new TaxiCalendarUpcomingDto(TaxiCalendarEntryDto.From(page.Items), page.NextCursor, page.HiddenCount, page.BeyondWindowAppCount, page.BeyondWindowFirstDate));
    }

    public static async Task<IResult> Past(
        string? cursor, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (!OwnerHttp.TryDateCursor(cursor, out var key)) return OwnerHttp.BadCursor();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var page = await reader.PastAsync(ctx, key, ct);
        return OkResponse(new OwnerPageDto<TaxiCalendarEntryDto>(TaxiCalendarEntryDto.From(page.Items), page.NextCursor));
    }

    public static async Task<IResult> Entry(
        Guid id, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var row = await reader.EntryAsync(ctx, id, ct);
        return row == null ? NotFoundResponse("Entry not found.") : OkResponse(TaxiCalendarEntryDto.From(row));
    }

    public static async Task<IResult> Create(
        TaxiCalendarEntryRequest request, IValidator<TaxiCalendarEntryRequest> validator, ClaimsPrincipal principal,
        OwnerCalendarReader reader, OwnerCalendarWriter writer, IRateLimitService limiter, HttpContext http,
        [FromServices] IConnectionMultiplexer? redis, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OwnerHttp.Invalid(validation);
        if (!OwnerCalendarHttp.TryTime(request.TimeOfDay, out var time)) return BadRequestResponse(OwnerCalendarHttp.TimeInvalid);
        var saved = false;
        Guid? district = null;
        var response = await OwnerHttp.WriteLimitAsync(limiter, http, OwnerRateLimitKeys.Write(me), async () =>
        {
            var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
            if (ctx == null) return fail!;
            district = ctx.DistrictId;
            var result = await writer.CreateAsync(ctx, request.Id, Input(request, time), ct);
            if (!result.Ok) return OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
            saved = true;
            return OkResponse(Write(result.Value!));
        });
        if (saved) await BumpAvailabilityAsync(redis, district);
        return response;
    }

    public static async Task<IResult> Update(
        Guid id, TaxiCalendarEntryRequest request, IValidator<TaxiCalendarEntryRequest> validator, ClaimsPrincipal principal,
        OwnerCalendarReader reader, OwnerCalendarWriter writer, IRateLimitService limiter, HttpContext http,
        [FromServices] IConnectionMultiplexer? redis, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return OwnerHttp.Invalid(validation);
        if (!OwnerCalendarHttp.TryTime(request.TimeOfDay, out var time)) return BadRequestResponse(OwnerCalendarHttp.TimeInvalid);
        var saved = false;
        Guid? district = null;
        var response = await OwnerHttp.WriteLimitAsync(limiter, http, OwnerRateLimitKeys.Write(me), async () =>
        {
            var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
            if (ctx == null) return fail!;
            district = ctx.DistrictId;
            var result = await writer.UpdateAsync(ctx, id, request.Version, Input(request, time), ct);
            if (!result.Ok) return OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
            saved = true;
            return OkResponse(Write(result.Value!));
        });
        if (saved) await BumpAvailabilityAsync(redis, district);
        return response;
    }

    public static async Task<IResult> Delete(
        Guid id, ClaimsPrincipal principal, OwnerCalendarReader reader, OwnerCalendarWriter writer, IRateLimitService limiter, HttpContext http,
        [FromServices] IConnectionMultiplexer? redis, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var saved = false;
        Guid? district = null;
        var response = await OwnerHttp.WriteLimitAsync(limiter, http, OwnerRateLimitKeys.Write(me), async () =>
        {
            var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
            if (ctx == null) return fail!;
            district = ctx.DistrictId;
            var error = await writer.DeleteAsync(ctx, id, ct);
            if (error != null) return OwnerCalendarHttp.Error(error, TaxiCalendarEntryDto.From);
            saved = true;
            return NoContentResponse();
        });
        if (saved) await BumpAvailabilityAsync(redis, district);
        return response;
    }

    public static async Task<IResult> Money(
        Guid id, TaxiMoneyNoteRequest request, ClaimsPrincipal principal,
        OwnerCalendarReader reader, MoneyNoteService money, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        return await OwnerHttp.WriteLimitAsync(limiter, http, OwnerRateLimitKeys.Write(me), async () =>
        {
            var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
            if (ctx == null) return fail!;
            var result = await money.SetAsync(ctx, id, request.Version, OwnerCalendarHttp.Money(request.FinalAmount, request.AdvanceReceived, request.PaidInFull), ct);
            return result.Ok ? OkResponse(TaxiCalendarEntryDto.From(result.Value!)) : OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
        });
    }

    public static async Task<IResult> Summary(
        string? month, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var result = await reader.SummaryAsync(ctx, month, ct);
        if (!result.Ok) return OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
        var s = result.Value!;
        return OkResponse(new TaxiMoneySummaryDto(s.Month, s.FinalTotal, s.ReceivedTotal, s.BalanceTotal, s.EntryCount, s.DueCount,
            TaxiCalendarEntryDto.From(s.TopBalances), s.PaymentEnabled));
    }

    public static async Task<IResult> BalanceDue(
        string? month, string? cursor, ClaimsPrincipal principal, OwnerCalendarReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (!OwnerHttp.TryNumberCursor(cursor, out var key)) return OwnerHttp.BadCursor();
        if (await OwnerHttp.ReadLimitAsync(limiter, http, OwnerRateLimitKeys.Read(me)) is { } denied) return denied;
        var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
        if (ctx == null) return fail!;
        var result = await reader.BalanceDueAsync(ctx, month, key, ct);
        if (!result.Ok) return OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
        return OkResponse(new OwnerPageDto<TaxiCalendarEntryDto>(TaxiCalendarEntryDto.From(result.Value!.Items), result.Value.NextCursor));
    }

    public static async Task<IResult> Reminder(
        TaxiReminderRequest request, ClaimsPrincipal principal, OwnerCalendarReader reader, OwnerCalendarWriter writer,
        IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!OwnerCalendarHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        return await OwnerHttp.WriteLimitAsync(limiter, http, OwnerRateLimitKeys.Write(me), async () =>
        {
            var (ctx, fail) = await OwnerCalendarHttp.ContextAsync(me, Kind, reader, ct);
            if (ctx == null) return fail!;
            var result = await writer.SetReminderAsync(ctx, request.On, ct);
            return result.Ok ? OkResponse(new { reminder = result.Value! }) : OwnerCalendarHttp.Error(result.Error!, TaxiCalendarEntryDto.From);
        });
    }

    public static ManualEntryInput Input(TaxiCalendarEntryRequest r, TimeOnly? time) => new(
        r.Label?.Trim() ?? string.Empty,
        r.DateFrom ?? default,
        r.DateTo ?? r.DateFrom ?? default,
        time,
        OwnerCalendarRules.Clean(r.FromPlace),
        OwnerCalendarRules.Clean(r.ToPlace),
        OwnerCalendarRules.Clean(r.Note),
        OwnerCalendarHttp.Money(r.FinalAmount, r.AdvanceReceived, r.PaidInFull),
        r.KeepVisible);

    // The keys a day-off save bumps (TaxiDayOffHandlers.Save): every dated taxi browse, search and popular count re-reads.
    public static Task BumpAvailabilityAsync(IConnectionMultiplexer? redis, Guid? districtId)
        => FeedCache.BumpAsync(redis, ListingCacheKeys.TaxiAvailBumpKeys([districtId]));

    private static TaxiCalendarEntryWriteDto Write(CalendarEntryWrite w) => new(TaxiCalendarEntryDto.From(w.Entry), w.Meters, w.Overlap);
}
