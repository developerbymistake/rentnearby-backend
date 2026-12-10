using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Buddy.Be3.Be3Sql;

namespace RentNearBy.Infrastructure.Services.Buddy.Be3;

// Every request write runs under the trip row lock.
public sealed partial class TripExpenseService
{
    private const string KindSql = """SELECT "Kind" AS "Value" FROM "Trips" WHERE "Id" = @trip""";

    private const string RequestInsertSql = """
        INSERT INTO "TripExpenseRequests" ("Id", "TripId", "RequesterId", "Amount", "Title", "Category", "DayNumber", "SplitMode",
                                           "Shares", "Note", "Status", "CreatedAt")
        VALUES (@id, @trip, @me, @amount, @title, @category, @day, @mode, @shares::jsonb, @note, 'Waiting', now())
        ON CONFLICT ("Id") DO NOTHING
        """;

    private const int RejectedRowsShown = 50;

    public async Task<ExpenseResult<ExpenseRequestListDto>> ListRequestsAsync(Guid tripId, Guid callerId, CancellationToken ct = default)
    {
        var trip = await access.GetAsync(tripId, callerId, ct);
        if (await RequestGateAsync(trip, ct) is { } gate) return ExpenseResult<ExpenseRequestListDto>.Fail(gate);
        var isOwner = trip!.Level == TripAccessLevel.Owner;
        var dto = new ExpenseRequestListDto { TripId = tripId, TripTitle = trip.Title, OwnerName = trip.OwnerName, IsOwner = isOwner };
        if (TripExpenseRules.Frozen(trip.EndDate, trip.CompletedAt, TodayIst)) return ExpenseResult<ExpenseRequestListDto>.Ok(dto);

        var travellers = await access.GetTravellersAsync(tripId, includeFormer: false, ct);
        var names = travellers.GroupBy(t => t.UserId).ToDictionary(g => g.Key, g => g.First().Name);
        var all = db.Set<TripExpenseRequest>().AsNoTracking().Where(r => r.TripId == tripId);
        var rows = isOwner
            ? await all.Where(r => r.Status == ExpenseRequestStatuses.Waiting).ToListAsync(ct)
            : await all.Where(r => r.RequesterId == callerId
                    && (r.Status == ExpenseRequestStatuses.Waiting || r.Status == ExpenseRequestStatuses.Rejected))
                .OrderByDescending(r => r.CreatedAt).Take(BuddyLimits.MaxWaitingRequests + RejectedRowsShown).ToListAsync(ct);
        rows = rows.Where(r => names.ContainsKey(r.RequesterId)).OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).ToList();
        var live = await LiveMatchesAsync(tripId, rows.Select(r => r.Amount).Distinct().ToList(), ct);
        var waiting = rows.Where(r => r.Status == ExpenseRequestStatuses.Waiting).ToList();
        dto.Items = rows.Select(r => Item(r, names[r.RequesterId], r.Status != ExpenseRequestStatuses.Waiting
            ? null
            : TripExpenseRules.FindDuplicate(r.DayNumber, r.Amount, r.Title,
                live.Concat(waiting.Where(o => o.Id != r.Id).Select(Match))))).ToList();
        return ExpenseResult<ExpenseRequestListDto>.Ok(dto);
    }

    public async Task<ExpenseResult<ExpenseRequestItemDto>> SubmitRequestAsync(
        Guid tripId, Guid requestId, Guid callerId, SaveExpenseRequestBodyDto body, CancellationToken ct = default)
    {
        var asExpense = new SaveExpenseRequestDto
        {
            OpId = body.OpId, Amount = body.Amount, Title = body.Title, Category = body.Category, DayNumber = body.DayNumber,
            PaidByUserId = callerId, SplitMode = body.SplitMode, Sharers = body.Sharers, Shares = body.Shares, Note = body.Note,
        };
        var inputError = TripExpenseRules.CheckInput(asExpense, out var input);
        if (inputError is not null) return ExpenseResult<ExpenseRequestItemDto>.Fail(inputError);

        Guid[]? told = null;
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            told = null;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockTripAsync(db, tripId, c);
            var trip = await access.GetAsync(tripId, callerId, c);
            if (await RequestGateAsync(trip, c) is { } gate) return ExpenseResult<ExpenseRequestItemDto>.Fail(gate);
            if (trip!.Level != TripAccessLevel.Viewer) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.BadRequest);
            var travellers = await access.GetTravellersAsync(tripId, includeFormer: true, c);
            var me = travellers.First(t => t.UserId == callerId);

            var stored = await db.Set<TripExpenseRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, c);
            if (stored is not null)
            {
                if (stored.TripId != tripId || stored.RequesterId != callerId)
                    return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.ExpenseIdTaken);
                // A replay answers OK only for the same content, so an edit sent again under the old id is never dropped.
                return TripExpenseRules.SameRequest(stored, input!)
                    ? ExpenseResult<ExpenseRequestItemDto>.Ok(Item(stored, me.Name, null))
                    : ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestStateChanged);
            }

            var today = TodayIst;
            if (TripExpenseRules.Frozen(trip.EndDate, trip.CompletedAt, today)) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.TripExpensesFrozen);
            if (!TripExpenseRules.IsOpen(trip.StartDate, today)) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.OpensAtStart);
            if (await db.Set<TripExpense>().AnyAsync(e => e.Id == requestId, c))
                return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.ExpenseIdTaken);
            var mine = await db.Set<TripExpenseRequest>().AsNoTracking()
                .Where(r => r.TripId == tripId && r.RequesterId == callerId && r.Status == ExpenseRequestStatuses.Waiting).ToListAsync(c);
            if (mine.Count >= BuddyLimits.MaxWaitingRequests) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestLimitReached);
            if (input!.DayNumber > TripExpenseRules.MaxDay(trip.DayCount)) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.InvalidDay);
            var current = TripExpenseRules.CurrentIds(travellers);
            if (TripExpenseRules.CheckPeople(input, current, null) is { } people) return ExpenseResult<ExpenseRequestItemDto>.Fail(people);
            var split = TripExpenseRules.Split(input, MoneyPeople.CanonicalOrder(travellers, []), current);
            if (split.Error is not null) return ExpenseResult<ExpenseRequestItemDto>.Fail(split.Error);

            var live = await LiveMatchesAsync(tripId, [input.Amount], c);
            var duplicate = TripExpenseRules.FindDuplicate(input.DayNumber, input.Amount, input.Title, live.Concat(mine.Select(Match)));
            if (duplicate is not null && !body.AllowDuplicate)
                return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.PossibleDuplicate, new DuplicateExpenseDto { Match = duplicate });

            var shares = TripExpenseRules.SharesJson(split.Shares);
            var inserted = await db.Database.ExecuteSqlRawAsync(RequestInsertSql,
            [
                Uuid("id", requestId), Uuid("trip", tripId), Uuid("me", callerId), Int("amount", input.Amount), Text("title", input.Title),
                Text("category", input.Category), Small("day", input.DayNumber), Text("mode", input.SplitMode), Text("shares", shares),
                Text("note", input.Note),
            ], c);
            if (inserted == 0) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.ExpenseIdTaken);

            await NotifyOwnerAsync(trip, travellers, callerId, c);
            await tx.CommitAsync(c);
            told = [trip.OwnerUserId, callerId];
            var row = new TripExpenseRequest
            {
                Id = requestId, TripId = tripId, RequesterId = callerId, Amount = input.Amount, Title = input.Title, Category = input.Category,
                DayNumber = (short)input.DayNumber, SplitMode = input.SplitMode, SharesJson = shares, Note = input.Note,
                Status = ExpenseRequestStatuses.Waiting, CreatedAt = time.GetUtcNow().UtcDateTime,
            };
            return ExpenseResult<ExpenseRequestItemDto>.Ok(Item(row, me.Name, duplicate), created: true);
        }, ct, logger), ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.TooManyRequests));

        await AfterRequestAsync(tripId, told);
        return result;
    }

    public async Task<ExpenseResult<SaveExpenseResponseDto>> AcceptRequestAsync(
        Guid tripId, Guid requestId, Guid callerId, Guid opId, CancellationToken ct = default)
    {
        Committed? done = null;
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            done = null;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            if (!await BuddyLocks.LockOwnedTripAsync(db, tripId, callerId, c))
                return ExpenseResult<SaveExpenseResponseDto>.Fail(NotOwnerError(await access.GetAsync(tripId, callerId, c)));
            var trip = await access.GetAsync(tripId, callerId, c);
            if (await RequestGateAsync(trip, c) is { } gate) return ExpenseResult<SaveExpenseResponseDto>.Fail(gate);
            var row = await db.Set<TripExpenseRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId && r.TripId == tripId, c);
            if (row is null) return ExpenseResult<SaveExpenseResponseDto>.Fail(BuddyErrorTypes.RequestNotFound);
            var travellers = await access.GetTravellersAsync(tripId, includeFormer: true, c);
            if (row.Status == ExpenseRequestStatuses.Accepted)
            {
                var probe = await ProbeAsync(tripId, requestId, opId, null, null, c);
                return probe.ExpenseId is null
                    ? ExpenseResult<SaveExpenseResponseDto>.Fail(BuddyErrorTypes.RequestStateChanged)
                    : ExpenseResult<SaveExpenseResponseDto>.Ok(Response(trip!, probe, MoneyPeople.CanonicalOrder(travellers, []), created: false));
            }
            if (row.Status != ExpenseRequestStatuses.Waiting) return ExpenseResult<SaveExpenseResponseDto>.Fail(BuddyErrorTypes.RequestStateChanged);
            if (!travellers.Any(t => t.UserId == row.RequesterId && t.Status == TripMemberStatuses.Joined))
                return ExpenseResult<SaveExpenseResponseDto>.Fail(BuddyErrorTypes.RequestNotFound);

            var shares = TripExpenseRules.ParseShares(row.SharesJson);
            var custom = row.SplitMode == SplitModes.Custom;
            var request = new SaveExpenseRequestDto
            {
                OpId = opId, Amount = row.Amount, Title = row.Title, Category = row.Category, DayNumber = row.DayNumber,
                PaidByUserId = row.RequesterId, SplitMode = row.SplitMode, Note = row.Note,
                Sharers = custom ? null : shares.Select(s => s.UserId).ToList(),
                Shares = custom ? shares.Select(s => new ExpenseShareDto { UserId = s.UserId, Share = s.Share }).ToList() : null,
            };
            if (TripExpenseRules.CheckInput(request, out var input) is { } invalid) return ExpenseResult<SaveExpenseResponseDto>.Fail(invalid);
            var (written, committed) = await WriteAsync(trip!, requestId, callerId, request, input!, row.RequesterId, c);
            if (!written.IsOk) return written;

            await DecideAsync(requestId, ExpenseRequestStatuses.Accepted, null, c);
            await ExpenseRequestCleanup.SyncNoticeAsync(db, [tripId], c);
            await tx.CommitAsync(c);
            done = committed;
            return written;
        }, ct, logger), ExpenseResult<SaveExpenseResponseDto>.Fail(BuddyErrorTypes.TooManyRequests));

        await AfterCommitAsync(done);
        return result;
    }

    public async Task<ExpenseResult<ExpenseRequestItemDto>> RejectRequestAsync(
        Guid tripId, Guid requestId, Guid callerId, string? reason, CancellationToken ct = default)
    {
        var clean = TripTextSafety.Clean(reason, int.MaxValue);
        if (clean.Length > BuddyLimits.RejectReasonMax) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.BadRequest);

        Guid[]? told = null;
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            told = null;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            if (!await BuddyLocks.LockOwnedTripAsync(db, tripId, callerId, c))
                return ExpenseResult<ExpenseRequestItemDto>.Fail(NotOwnerError(await access.GetAsync(tripId, callerId, c)));
            var trip = await access.GetAsync(tripId, callerId, c);
            if (await RequestGateAsync(trip, c) is { } gate) return ExpenseResult<ExpenseRequestItemDto>.Fail(gate);
            var row = await db.Set<TripExpenseRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId && r.TripId == tripId, c);
            if (row is null) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestNotFound);
            var travellers = await access.GetTravellersAsync(tripId, includeFormer: true, c);
            var requester = travellers.FirstOrDefault(t => t.UserId == row.RequesterId);
            var name = requester?.Name ?? string.Empty;
            if (row.Status == ExpenseRequestStatuses.Rejected) return ExpenseResult<ExpenseRequestItemDto>.Ok(Item(row, name, null));
            if (row.Status != ExpenseRequestStatuses.Waiting) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestStateChanged);
            if (requester?.Status != TripMemberStatuses.Joined) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestNotFound);
            if (TripExpenseRules.Frozen(trip!.EndDate, trip.CompletedAt, TodayIst)) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.TripExpensesFrozen);

            var stored = clean.Length == 0 ? null : clean;
            await DecideAsync(requestId, ExpenseRequestStatuses.Rejected, stored, c);
            row.Status = ExpenseRequestStatuses.Rejected;
            row.RejectReason = stored;
            await ExpenseRequestCleanup.SyncNoticeAsync(db, [tripId], c);
            await notices.PushAsync([BuddyPushCopy.TripExpenseRequestRejected(row.RequesterId, requestId, tripId, trip.OwnerName)], c);
            await tx.CommitAsync(c);
            told = [trip.OwnerUserId, row.RequesterId];
            return ExpenseResult<ExpenseRequestItemDto>.Ok(Item(row, name, null));
        }, ct, logger), ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.TooManyRequests));

        await AfterRequestAsync(tripId, told);
        return result;
    }

    public async Task<ExpenseResult<ExpenseRequestItemDto>> WithdrawRequestAsync(
        Guid tripId, Guid requestId, Guid callerId, CancellationToken ct = default)
    {
        Guid[]? told = null;
        var result = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            told = null;
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            await BuddyLocks.LockTripAsync(db, tripId, c);
            var trip = await access.GetAsync(tripId, callerId, c);
            if (await RequestGateAsync(trip, c) is { } gate) return ExpenseResult<ExpenseRequestItemDto>.Fail(gate);
            var row = await db.Set<TripExpenseRequest>().AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == requestId && r.TripId == tripId && r.RequesterId == callerId, c);
            if (row is null) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestNotFound);
            var travellers = await access.GetTravellersAsync(tripId, includeFormer: false, c);
            var name = travellers.FirstOrDefault(t => t.UserId == callerId)?.Name ?? string.Empty;
            if (row.Status == ExpenseRequestStatuses.Withdrawn) return ExpenseResult<ExpenseRequestItemDto>.Ok(Item(row, name, null));
            if (row.Status == ExpenseRequestStatuses.Accepted) return ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.RequestStateChanged);

            await DecideAsync(requestId, ExpenseRequestStatuses.Withdrawn, row.RejectReason, c);
            row.Status = ExpenseRequestStatuses.Withdrawn;
            await ExpenseRequestCleanup.SyncNoticeAsync(db, [tripId], c);
            await tx.CommitAsync(c);
            told = [trip!.OwnerUserId, callerId];
            return ExpenseResult<ExpenseRequestItemDto>.Ok(Item(row, name, null));
        }, ct, logger), ExpenseResult<ExpenseRequestItemDto>.Fail(BuddyErrorTypes.TooManyRequests));

        await AfterRequestAsync(tripId, told);
        return result;
    }

    private async Task<string?> RequestGateAsync(TripAccessInfo? trip, CancellationToken ct)
    {
        if (trip is null) return BuddyErrorTypes.TripNotFound;
        if (trip.Level == TripAccessLevel.Former) return BuddyErrorTypes.NotOnTrip;
        var kind = (await db.Database.SqlQueryRaw<string>(KindSql, Uuid("trip", trip.TripId)).ToListAsync(ct)).FirstOrDefault();
        return kind == OutingKinds.Event ? BuddyErrorTypes.BadRequest : null;
    }

    private async Task<List<ExpenseMatchDto>> LiveMatchesAsync(Guid tripId, List<int> amounts, CancellationToken ct)
        => await db.Set<TripExpense>().AsNoTracking()
            .Where(e => e.TripId == tripId && e.DeletedAt == null && amounts.Contains(e.Amount))
            .Select(e => new ExpenseMatchDto { Title = e.Title, Amount = e.Amount, DayNumber = e.DayNumber, PaidByUserId = e.PaidByUserId })
            .ToListAsync(ct);

    private async Task NotifyOwnerAsync(TripAccessInfo trip, IReadOnlyList<TripTraveller> travellers, Guid requesterId, CancellationToken ct)
    {
        var joined = travellers.Where(t => t.Status == TripMemberStatuses.Joined).Select(t => t.UserId).ToList();
        var waiting = await db.Set<TripExpenseRequest>().AsNoTracking()
            .Where(r => r.TripId == trip.TripId && r.Status == ExpenseRequestStatuses.Waiting && joined.Contains(r.RequesterId))
            .Select(r => r.RequesterId)
            .ToListAsync(ct);
        Guid? actor = waiting.Distinct().Count() == 1 ? requesterId : null;
        await notices.UpsertAsync([new NoticeUpsert(trip.OwnerUserId, NoticeKinds.ExpenseRequests, trip.TripId, actor, null, waiting.Count)], ct);
        var requester = travellers.First(t => t.UserId == requesterId);
        await notices.PushAsync(
            [BuddyPushCopy.TripExpenseRequest(trip.OwnerUserId, trip.TripId, MoneyPeople.PushName(requester, travellers), time.GetUtcNow().UtcDateTime)], ct);
    }

    private Task DecideAsync(Guid requestId, string status, string? reason, CancellationToken ct)
    {
        DateTime? at = time.GetUtcNow().UtcDateTime;
        return db.Set<TripExpenseRequest>().Where(r => r.Id == requestId).ExecuteUpdateAsync(x => x
            .SetProperty(r => r.Status, status)
            .SetProperty(r => r.RejectReason, reason)
            .SetProperty(r => r.DecidedAt, at), ct);
    }

    private async Task AfterRequestAsync(Guid tripId, Guid[]? told)
    {
        if (told is null) return;
        notices.Wake();
        try
        {
            await hints.TripExpenseRequestsChangedAsync(tripId, told);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "buddy.expenses.hint_failed {TripId}", tripId);
        }
    }

    private static ExpenseMatchDto Match(TripExpenseRequest r)
        => new() { Title = r.Title, Amount = r.Amount, DayNumber = r.DayNumber, PaidByUserId = r.RequesterId };

    private static ExpenseRequestItemDto Item(TripExpenseRequest r, string requesterName, ExpenseMatchDto? duplicate) => new()
    {
        Id = r.Id,
        RequesterId = r.RequesterId,
        RequesterName = requesterName,
        Title = r.Title,
        Category = r.Category,
        Amount = r.Amount,
        DayNumber = r.DayNumber,
        SharedBy = TripExpenseRules.ParseShares(r.SharesJson).Count,
        Status = r.Status,
        Reason = r.Status == ExpenseRequestStatuses.Rejected ? r.RejectReason : null,
        PossibleDuplicate = duplicate is not null,
        Duplicate = duplicate,
        CreatedAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc),
    };
}
