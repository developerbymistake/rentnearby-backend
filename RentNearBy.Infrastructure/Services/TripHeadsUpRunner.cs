using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Infrastructure.Services;

// The 15 day and 7 day pushes (TripTimerService pass "heads"; trip reminders contract 3.2). Between 09:00 and 12:00 IST,
// keyset pages of only un-done trips, one transaction per trip: the TripPushLog claims and the inbox rows with their outbox
// rows are written together (InboxPush.Stage), the relay does the rest. Run twice or on two instances, the unique key lets
// one write. A server that was down catches up the next morning with the real number of days; below 5 days nothing is sent.
public static class TripHeadsUpRunner
{
    private static readonly string Member = TripMemberStatuses.Joined;

    // Trips with somebody still to tell: the unmuted owner (d15, or d7 once 7 days or less are left) or the Joined members
    // (d15m). Served by ix_trips_startdate.
    internal static readonly string CandidatesSql = $"""
        SELECT t."Id" AS "Value" FROM "Trips" t
        JOIN "Users" o ON o."Id" = t."OwnerUserId" AND {SocialSql.ActiveSeeker("o")}
        WHERE t."State" = '{OutingStates.Active}' AND t."StartDate" IS NOT NULL AND t."StartDate" >= @from AND t."StartDate" <= @to
          AND ((t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Exact}') OR t."Kind" = '{OutingKinds.Event}'
               OR t."Kind" = '{OutingKinds.Ride}')
          AND t."LockedAt" IS NULL AND t."HiddenByAdminAt" IS NULL AND t."CreatedAt" < @createdBefore
          AND (@after::uuid IS NULL OR t."Id" > @after::uuid)
          AND ((t."MutedAt" IS NULL AND (
                  NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd15:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD'))
                  OR (t."StartDate" <= @second AND NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd7:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD')))))
            OR (NOT EXISTS (SELECT 1 FROM "TripPushLogs" p
                              WHERE p."DedupeKey" = 'd15m:' || t."Id"::text || ':' || to_char(t."StartDate", 'YYYYMMDD'))
                AND EXISTS (SELECT 1 FROM "TripMembers" m JOIN "Users" u ON u."Id" = m."UserId" AND {SocialSql.ActiveSeeker("u")}
                            WHERE m."TripId" = t."Id" AND m."Status" = '{Member}'
                              AND NOT {SocialSql.BlockedEitherWay("m.\"UserId\"", "t.\"OwnerUserId\"")})))
        ORDER BY t."Id"
        LIMIT @take
        """;

    // The members who get the 15 day push: Joined, active seekers, no block with the owner either way. One statement per trip.
    internal static readonly string MembersSql = $"""
        SELECT m."UserId" AS "Value" FROM "TripMembers" m
        JOIN "Users" u ON u."Id" = m."UserId" AND {SocialSql.ActiveSeeker("u")}
        WHERE m."TripId" = @trip AND m."Status" = '{Member}' AND NOT {SocialSql.BlockedEitherWay("m.\"UserId\"", "@owner")}
        ORDER BY m."UserId"
        """;

    public static async Task<int> RunAsync(
        ApplicationDbContext db, IUnitOfWork unitOfWork, ITripNotifier notifier, IOutboxSignal? signal, DateTime nowUtc, int take,
        ILogger logger, CancellationToken ct)
    {
        if (!TripHeadsUpRules.InHours(nowUtc)) return 0;
        var today = IstTime.TodayIst(nowUtc);
        var done = 0;
        Guid? after = null;
        while (!ct.IsCancellationRequested)
        {
            var ids = await db.Database.SqlQueryRaw<Guid>(CandidatesSql,
                new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = TripHeadsUpRules.FromDate(today) },
                new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = TripHeadsUpRules.ToDate(today) },
                new NpgsqlParameter("second", NpgsqlDbType.Date) { Value = TripHeadsUpRules.SecondDate(today) },
                new NpgsqlParameter("createdBefore", NpgsqlDbType.TimestampTz) { Value = TripHeadsUpRules.CreatedBeforeUtc(today) },
                new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value },
                new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take }).ToListAsync(ct);
            if (ids.Count == 0) break;
            done += await PageAsync(db, unitOfWork, notifier, signal, ids, today, nowUtc, logger, ct);
            if (ids.Count < take) break;
            after = ids[^1];
        }
        return done;
    }

    // The page's trips, owner enquiries and taxi requests are loaded once; then each trip on its own.
    private static async Task<int> PageAsync(
        ApplicationDbContext db, IUnitOfWork unitOfWork, ITripNotifier notifier, IOutboxSignal? signal, IReadOnlyList<Guid> ids,
        DateOnly today, DateTime nowUtc, ILogger logger, CancellationToken ct)
    {
        List<Trip> trips;
        ILookup<Guid, TripEnquiry> enquiries;
        Dictionary<Guid, TripTaxiRequestSummary> taxis;
        try
        {
            trips = await db.Trips.AsNoTracking().Where(t => ids.Contains(t.Id)).OrderBy(t => t.Id).ToListAsync(ct);
            enquiries = (await unitOfWork.TripEnquiries.GetByTripsAsync(ids.ToList()))
                .Where(e => e.TripId != null).ToLookup(e => e.TripId!.Value);
            taxis = await TripTaxiRequestReads.ReadManyAsync(db, trips, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Trip timer: heads up page load failed for {Count} trips", ids.Count);
            return 0;
        }

        var done = 0;
        foreach (var trip in trips)
        {
            if (ct.IsCancellationRequested) break;
            if (trip.OwnerUserId is not { } owner || trip.StartDate is not { } start) continue;
            try
            {
                var own = enquiries[trip.Id].Where(e => e.TravellerUserId == owner).ToList();
                // An event has no stay part, a ride no taxi part.
                var stay = OutingKinds.HasDestination(trip.Kind) ? TripArrangeRules.Stay(own) : null;
                var taxi = trip.Kind == OutingKinds.Ride ? null : TripArrangeRules.Taxi(own, taxis.GetValueOrDefault(trip.Id));
                done += await SendAsync(db, unitOfWork, notifier, signal, trip.Id, owner, start,
                    trip.Kind, stay, taxi, today, nowUtc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Trip timer: heads up failed for {TripId}", trip.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return done;
    }

    // One transaction per trip. The state is read again inside it; a moved date, a lock, a hide or a completion since the page
    // load writes nothing. Mute silences the owner only (and leaves his keys open, so unmuting inside the window still tells him).
    private static async Task<int> SendAsync(
        ApplicationDbContext db, IUnitOfWork unitOfWork, ITripNotifier notifier, IOutboxSignal? signal, Guid tripId, Guid owner,
        DateOnly start, string kind, ArrangePart? stay, ArrangePart? taxi, DateOnly today, DateTime nowUtc, CancellationToken ct)
    {
        var rows = new List<NotificationEvent>();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var facts = await db.Trips.AsNoTracking()
                .Where(t => t.Id == tripId && t.State == OutingStates.Active && t.LockedAt == null && t.HiddenByAdminAt == null
                            && t.StartDate == start)
                .Select(t => new { t.MutedAt })
                .FirstOrDefaultAsync(ct);
            if (facts is null) return 0;

            var firstKey = TripHeadsUpRules.FirstKey(tripId, start);
            var secondKey = TripHeadsUpRules.SecondKey(tripId, start);
            var membersKey = TripHeadsUpRules.MembersKey(tripId, start);
            string[] keys = [firstKey, secondKey, membersKey];
            var claimed = (await db.Set<TripPushLog>().AsNoTracking()
                .Where(p => keys.Contains(p.DedupeKey))
                .Select(p => p.DedupeKey)
                .ToListAsync(ct)).ToHashSet();

            Task<bool> Claim(string key, string kind) => unitOfWork.TripPushLogs.TryInsertAsync(new TripPushLog
            {
                Id = Guid.NewGuid(), TripId = tripId, DedupeKey = key, Kind = kind, SentAt = nowUtc,
            });

            var daysLeft = start.DayNumber - today.DayNumber;
            var wrote = false;

            var step = facts.MutedAt == null
                ? TripHeadsUpRules.OwnerStep(daysLeft, claimed.Contains(firstKey), claimed.Contains(secondKey))
                : HeadsUpStep.Nothing;
            if (step.Type is { } type && await Claim(step.ClaimFirst ? firstKey : secondKey, type))
            {
                wrote = true;
                if (step.ClaimFirst && step.ClaimSecond) await Claim(secondKey, type);
                var first = type == NotificationTypes.TripStartsIn15Days;
                var body = first
                    ? TripReminderNotifications.FirstOwnerBody(stay, taxi)
                    : TripReminderNotifications.StillMissingBody(stay, taxi);
                // Nothing missing: the claim stays and nothing is sent.
                if (body is not null)
                    rows.Add(TripReminderNotifications.HeadsUp(owner, tripId, type,
                        first ? TripReminderNotifications.FirstTitle(kind, daysLeft) : TripReminderNotifications.SecondTitle(daysLeft),
                        body));
            }

            if (!claimed.Contains(membersKey) && daysLeft >= TripHeadsUpRules.FloorDays && daysLeft <= TripHeadsUpRules.FirstDays)
            {
                var members = await db.Database.SqlQueryRaw<Guid>(MembersSql,
                    new NpgsqlParameter("trip", NpgsqlDbType.Uuid) { Value = tripId },
                    new NpgsqlParameter("owner", NpgsqlDbType.Uuid) { Value = owner }).ToListAsync(ct);
                // Nobody to tell: no claim, so a later joiner's run still can.
                if (members.Count > 0 && await Claim(membersKey, NotificationTypes.TripStartsIn15Days))
                {
                    wrote = true;
                    rows.AddRange(members.Select(m => TripReminderNotifications.HeadsUp(m, tripId, NotificationTypes.TripStartsIn15Days,
                        TripReminderNotifications.FirstTitle(kind, daysLeft), TripReminderNotifications.MemberFirstBody(kind))));
                }
            }

            if (!wrote) return 0;
            // The title counts the days from today, so a push held back (broker or relay down) is dropped after the IST day.
            var expires = IstTime.IstMidnightUtc(today.AddDays(1));
            foreach (var row in rows) InboxPush.Stage(db, row, nowUtc, expiresAtUtc: expires);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        if (rows.Count > 0)
        {
            signal?.Wake();
            await notifier.PublishLiveAsync(rows);
        }
        return rows.Count;
    }
}
