using System.Security.Claims;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Api.Extensions.ApiResults;
using TravelRules = RentNearBy.Core.Models.Outings.TripTravelRules;

namespace RentNearBy.Api.Handlers;

// PUT /trips/{tripId}/travel (07 3.1, LANES BE-6 final fix): the ONLY writer of plan dates after create (exact or rough)
// and of the party (adults, children). Owner only (anyone else 404), version = EditVersion, OutingWriteGate, and the taxi /
// stay lock (PlanLocked) while a taxi request or a booked stay is active. Members get ONE coalesced PlanUpdated. Answers
// the outing page.
public static class TripTravelHandlers
{
    private const string LockTimeoutSql = "SET LOCAL lock_timeout = '1s'";

    public static async Task<IResult> Put(
        Guid tripId, TravelRequest body, IValidator<TravelRequest> validator, ClaimsPrincipal principal, ApplicationDbContext db,
        IRateLimitService limiter, HttpContext http, ISeekerLimits seekerLimits, INoticeWriter notices, ITripGroupChat groupChat, IBuddyLiveHints hints, OutingReader reader,
        ITripChatService chat, ITripNotifier notifier, IUnitOfWork unitOfWork, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(body, ct);
        if (!validation.IsValid)
        {
            var first = validation.Errors[0];
            return ErrorResponse(400, first.ErrorMessage, first.ErrorCode, first.ErrorCode == SocialErrorTypes.InvalidPlan
                ? new { field = first.PropertyName.EndsWith("Mode", StringComparison.Ordinal) ? "when" : "version" }
                : null);
        }
        return await BuddyHttp.ActionLimitAsync(limiter, http, OutingRateLimits.Travel(me),
            () => PutCoreAsync(tripId, body, me, db, seekerLimits, notices, groupChat, hints, reader, chat, notifier, unitOfWork, loggers, ct));
    }

    private static async Task<IResult> PutCoreAsync(
        Guid tripId, TravelRequest body, Guid me, ApplicationDbContext db, ISeekerLimits seekerLimits, INoticeWriter notices,
        ITripGroupChat groupChat, IBuddyLiveHints hints, OutingReader reader, ITripChatService chat, ITripNotifier notifier,
        IUnitOfWork unitOfWork, ILoggerFactory loggers, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var today = IstTime.TodayIst(now);
        var trip = await OwnTripAsync(db, tripId, me, ct);
        if (trip is null) return NotFound();
        if (await TaxiOutingGate.RefusalAsync(trip, me, seekerLimits, ct) is { } gated) return Refusal(gated);
        if (trip.EditVersion != body.Version) return VersionConflict(trip.EditVersion);

        var decision = TravelRules.Check(body, FactsOf(trip), today, now);
        if (decision.ErrorType is { } invalid) return Error(invalid, decision.ErrorData);
        var write = decision.Write!;
        if (write.SameAs(FactsOf(trip))) return await AnswerAsync(reader, me, tripId, ct);

        // Fast refusal before the lock; the same rule runs again under it.
        var planLock = await TripPlanLockReader.ReadAsync(db, tripId, ct);
        if (LockRefusal(planLock, trip, write) is { } lockedEarly) return Refusal(lockedEarly);

        var pushes = new List<TripPendingPush>();
        var posts = new List<TripChatPost>();
        var datesMoved = write.Start != trip.StartDate || write.End != trip.EndDate || write.DateMode != trip.DateMode;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            var locked = await TripGuards.LockTripRowAsync(db, tripId);
            if (locked is null || locked.OwnerUserId != me || locked.State == OutingStates.Deleted)
            {
                await tx.RollbackAsync(ct);
                return NotFound();
            }
            if (await TaxiOutingGate.RefusalAsync(locked, me, seekerLimits, ct) is { } gatedNow)
            {
                await tx.RollbackAsync(ct);
                return Refusal(gatedNow);
            }
            if (locked.EditVersion != body.Version)
            {
                await tx.RollbackAsync(ct);
                return VersionConflict(locked.EditVersion);
            }
            // A taxi request or a stay booking created after the early check is seen here: it holds the same trip row lock.
            var planLockNow = await TripPlanLockReader.ReadAsync(db, tripId, ct);
            if (LockRefusal(planLockNow, locked, write) is { } lockedNow)
            {
                await tx.RollbackAsync(ct);
                return Refusal(lockedNow);
            }

            // Manual place days follow the dates: a rough plan has none, a shorter plan drops the days past its end.
            var maxDay = write.DateMode == OutingDateModes.Exact && write.Start is { } s && write.End is { } e
                ? OutingClock.Nights(s, e) + 1
                : 0;
            var daysCleared = locked.Kind == OutingKinds.Plan && datesMoved
                ? await db.TripPlaces.Where(p => p.TripId == tripId && p.DayNumber != null && p.DayNumber > maxDay)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.DayNumber, (short?)null), ct)
                : 0;

            var updated = await db.Trips.Where(t => t.Id == tripId && t.EditVersion == body.Version)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(t => t.DateMode, write.DateMode)
                    .SetProperty(t => t.StartDate, write.Start)
                    .SetProperty(t => t.EndDate, write.End)
                    .SetProperty(t => t.WindowMonths, write.WindowMonths)
                    .SetProperty(t => t.WindowUntil, write.WindowUntil)
                    .SetProperty(t => t.EndsAt, write.EndsAt)
                    .SetProperty(t => t.Adults, write.Adults)
                    .SetProperty(t => t.Children, write.Children)
                    .SetProperty(t => t.PlacesVersion, t => daysCleared > 0 ? t.PlacesVersion + 1 : t.PlacesVersion)
                    .SetProperty(t => t.EditVersion, t => t.EditVersion + 1)
                    .SetProperty(t => t.UpdatedAt, now), ct);
            if (updated == 0)
            {
                await tx.RollbackAsync(ct);
                return VersionConflict(locked.EditVersion);
            }

            if (datesMoved) await CloseAsksOutsideAsync(db, chat, locked.Id, me, write, posts, pushes, now, ct);
            await groupChat.OnOutingChangedAsync(tripId, ct);
            await TellMembersAsync(db, notices, me, tripId, locked.Kind, now, ct);
            await tx.CommitAsync(ct);
        }

        notices.Wake();
        await hints.PlanWatchersAsync(tripId, OutingLive.Page);
        if (posts.Count > 0 || pushes.Count > 0)
            await TripEnquiryHandlers.AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        loggers.CreateLogger("TripTravel").LogInformation("outing.travel {UserId} {TripId}", me, tripId);
        return await AnswerAsync(reader, me, tripId, ct);
    }

    public static TripTravelFacts FactsOf(Trip t)
        => new(t.Kind, t.DateMode, t.StartDate, t.EndDate, t.WindowMonths, t.WindowUntil, t.EventAt, t.EndsAt, t.Adults, t.Children);

    // 07 D7: city, dates, date mode and people are frozen while a taxi request or a booked stay is active.
    // The party a driver or host was shown is the stored one, else the going default the sheets show.
    private static TripLockRefusal? LockRefusal(TripPlanLockState planLock, Trip trip, TripTravelWrite write)
    {
        var (defaultAdults, defaultChildren) = OutingFields.DefaultParty(trip.MemberCount);
        var stored = new PlanLockFacts(trip.CityKey, trip.StartDate, trip.EndDate, trip.DateMode,
            trip.Adults ?? (short)defaultAdults, trip.Children ?? (short)defaultChildren, trip.EventAt, trip.PlaceName);
        var incoming = stored with
        {
            Start = write.Start, End = write.End, DateMode = write.DateMode, Adults = write.Adults, Children = write.Children,
        };
        return TripPlanLock.UpdateRefusal(planLock.Reason, planLock.RequestId, stored, incoming, planLock.EnquiryId);
    }

    // Unconfirmed stay asks with a night outside the new dates can never get an offer: they close and the host is told.
    // Booked rows cannot exist here (a booked stay locks the dates).
    private static async Task CloseAsksOutsideAsync(
        ApplicationDbContext db, ITripChatService chat, Guid tripId, Guid me, TripTravelWrite write, List<TripChatPost> posts,
        List<TripPendingPush> pushes, DateTime now, CancellationToken ct)
    {
        var open = await db.TripEnquiries
            .Where(x => x.TripId == tripId && x.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.Withdrawable.Contains(x.Status))
            .ToListAsync(ct);
        foreach (var x in open.Where(x => TripDateRules.OutsideWindow(write.Start, write.End, x.CheckIn, x.CheckOut)))
        {
            x.Status = TripEnquiryStatuses.Closed;
            x.FailReason = TripCloseReasons.TripDatesChanged;
            x.UpdatedAt = now;
            await TripEnquiryOps.CloseOpenOfferAsync(db, chat, x, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
            await TripEnquiryOps.PostSystemAsync(db, chat, x, me, TripSystemLines.TripDatesChanged, posts);
            pushes.Add(new TripPendingPush(x, x.OwnerUserId, TripEnquiryHandlers.EnquiryClosedByDateChange));
        }
        await db.SaveChangesAsync(ct);
    }

    private static readonly string MembersToTellSql = $"""
        SELECT m."UserId", COALESCE(p."NotifyPlanUpdates", true) AS "Push"
        FROM "TripMembers" m
        LEFT JOIN "UserProfiles" p ON p."UserId" = m."UserId"
        WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}'
        """;

    // ONE coalesced PlanUpdated per member (push key per 15 min, OutingPushKeys.Updated); the notice row always.
    private static async Task TellMembersAsync(
        ApplicationDbContext db, INoticeWriter notices, Guid me, Guid tripId, string kind, DateTime now, CancellationToken ct)
    {
        var members = await db.Database.SqlQueryRaw<MemberToTell>(MembersToTellSql,
            new Npgsql.NpgsqlParameter("trip", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = tripId }).ToListAsync(ct);
        if (members.Count == 0) return;
        var ownerName = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).FirstOrDefaultAsync(ct);
        await notices.UpsertAsync(members.Select(m => new NoticeUpsert(m.UserId, NoticeKinds.PlanUpdated, tripId, me)).ToList(), ct);
        var pushes = members.Where(m => m.Push).Select(m => OutingPushCopy.Updated(m.UserId, tripId, kind, ownerName, now)).ToList();
        if (pushes.Count > 0) await notices.PushAsync(pushes, ct);
    }

    private sealed class MemberToTell
    {
        public Guid UserId { get; set; }
        public bool Push { get; set; }
    }

    private static Task<Trip?> OwnTripAsync(ApplicationDbContext db, Guid tripId, Guid me, CancellationToken ct)
        => db.Trips.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tripId && t.OwnerUserId == me && t.State != OutingStates.Deleted, ct);

    private static async Task<IResult> AnswerAsync(OutingReader reader, Guid me, Guid tripId, CancellationToken ct)
        => await reader.PageAsync(me, tripId, ct) is { } page ? OkResponse(page) : NotFound();

    private static IResult NotFound() => ErrorResponse(404, SocialErrorTypes.MessageOf(SocialErrorTypes.TripNotFound), SocialErrorTypes.TripNotFound);

    private static IResult VersionConflict(int version) => Error(SocialErrorTypes.TripVersionConflict, new { version });

    private static IResult Error(string type, object? data = null)
        => ErrorResponse(SocialErrorTypes.StatusOf(type), SocialErrorTypes.MessageOf(type), type, data);

    private static IResult Refusal(TaxiRequestError e) => ErrorResponse(e.Status, e.Message, e.Type, e.Data);

    private static IResult Refusal(TripLockRefusal r) => ErrorResponse(r.StatusCode, r.Message, r.ErrorType, r.Data);
}
