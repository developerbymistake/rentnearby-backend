using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Owner.Be4.OwnerJobSql;

namespace RentNearBy.Infrastructure.Services.Owner.Be4;

// F1 / D11: the evening-before alert (18:00 IST) for EVERY owner, Free included, RemindersOn ignored, whatever the listing's review
// status (a listing back in review keeps its bookings). One push per app booking that starts tomorrow (Auto, not cancelled), and one
// inbox row + push to the traveller of that booking. The keys are send-once, so a rerun the same evening writes nothing new.
// Per batch of calendar entries (keyset by Id on ix_calendarentries_auto_datefrom) one short transaction: one select, the owner
// outbox insert, the traveller insert. Nothing runs in quiet hours (22-07 IST).
public abstract class OwnerEveAlertJob(
    ApplicationDbContext db,
    IOwnerNotifier notifier,
    IOptions<OwnerFeatureOptions> options,
    TimeProvider clock,
    ILogger logger) : IBuddyFeatureJob
{
    public const int QuietFrom = 22;
    public const int QuietTo = 7;
    public const int LateHour = 21;

    protected abstract string Kind { get; }

    protected abstract OwnerPush Build(Guid userId, EveEntry entry, DateOnly tomorrow);

    // entry.TravellerUserId, SourceType and SourceId are set.
    protected abstract InboxPushSpec BuildTraveller(EveEntry entry, DateOnly tomorrow);

    // Columns ListingName and TripId of the traveller's line, and the joins they need.
    protected abstract string TravellerColumns { get; }

    protected virtual string TravellerJoins => string.Empty;

    public abstract string Name { get; }

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public virtual TimeOnly? DailyAtIst => ParseIstTime(options.Value.EveAlertIst) ?? new TimeOnly(IstTime.EveHour, 0);

    public string BatchSql => $"""
        SELECT e."Id" AS "EntryId", l."UserId", e."TravellerUserId", e."SourceType", e."SourceId", e."Label", e."Detail", e."FromPlace",
               {TravellerColumns}
        FROM "CalendarEntries" e
        JOIN {Table(Kind)} l ON l."Id" = e."ListingId" AND NOT l."IsDeleted"
        JOIN "Users" u ON u."Id" = l."UserId" AND u."IsActive"
        {TravellerJoins}
        WHERE e."Kind" = '{CalendarEntryKinds.Auto}' AND NOT e."Cancelled" AND e."ListingKind" = '{Kind}' AND e."DateFrom" = @tomorrow
          AND e."Id" > @after
        ORDER BY e."Id"
        LIMIT @n
        """;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (IstTime.IsQuiet(now, QuietFrom, QuietTo))
        {
            logger.LogInformation("owner.eve {Kind} skipped: quiet hours", Kind);
            return 0;
        }

        var tomorrow = IstTime.TodayIst(now).AddDays(1);
        var sql = BatchSql;
        var batch = Math.Clamp(options.Value.JobBatch, 1, 5000);
        var after = Guid.Empty;
        var sent = 0;
        while (true) // batch-loop
        {
            var cursor = after;
            var (rows, written) = await PgRetry.OnceAsync(db, async c =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var entries = await db.Database.SqlQueryRaw<EveEntry>(sql, Uuid("after", cursor), Int("n", batch), Date("tomorrow", tomorrow)).ToListAsync(c);
                var pushes = Plan(entries, tomorrow);
                await notifier.PushAsync(pushes, c);
                var told = await InboxPush.WriteOnceAsync(db, PlanTravellers(entries, tomorrow), c);
                await tx.CommitAsync(c);
                return (entries, pushes.Count + told);
            }, ct, logger);
            sent += written;
            if (rows.Count < batch) break;
            after = rows[^1].EntryId;
        }
        if (sent > 0) notifier.Wake();
        return sent;
    }

    // Pure: one owner push per booking that starts tomorrow.
    public IReadOnlyList<OwnerPush> Plan(IReadOnlyList<EveEntry> entries, DateOnly tomorrow)
        => entries.Select(e => Build(e.UserId, e, tomorrow)).ToList();

    // Pure: one traveller line per booking (the key is the booking, so the late pass and several entries of it count once).
    public IReadOnlyList<InboxPushSpec> PlanTravellers(IReadOnlyList<EveEntry> entries, DateOnly tomorrow)
        => entries.Where(e => e.TravellerUserId != null && e.SourceType != null && e.SourceId != null)
            .Select(e => BuildTraveller(e, tomorrow))
            .GroupBy(s => s.Key)
            .Select(g => g.First())
            .ToList();

    // One calendar entry. Label and Detail are the owner's own words about the guest: never part of the traveller's line.
    public sealed class EveEntry
    {
        public Guid EntryId { get; set; }
        public Guid UserId { get; set; }
        public Guid? TravellerUserId { get; set; }
        public string? SourceType { get; set; }
        public Guid? SourceId { get; set; }
        public string? Label { get; set; }
        public string? Detail { get; set; }
        public string? FromPlace { get; set; }
        public string? ListingName { get; set; }
        public Guid? TripId { get; set; }
    }
}

public class StayEveAlertJob(
    ApplicationDbContext db, IOwnerNotifier notifier, IOptions<OwnerFeatureOptions> options, TimeProvider clock, ILogger<StayEveAlertJob> logger)
    : OwnerEveAlertJob(db, notifier, options, clock, logger)
{
    public override string Name => "owner.eve.stay";

    protected override string Kind => ListingKinds.Stay;

    protected override string TravellerColumns => "l.\"Name\" AS \"ListingName\", NULL::uuid AS \"TripId\"";

    protected override OwnerPush Build(Guid userId, EveEntry entry, DateOnly tomorrow)
        => StayOwnerPushCopy.CheckInTomorrow(userId, entry.EntryId, tomorrow, entry.Label, entry.Detail);

    protected override InboxPushSpec BuildTraveller(EveEntry entry, DateOnly tomorrow)
        => InboxPushCopy.CheckInTomorrow(entry.TravellerUserId!.Value, entry.SourceType!, entry.SourceId!.Value, tomorrow, entry.ListingName);
}

public class TaxiEveAlertJob(
    ApplicationDbContext db, IOwnerNotifier notifier, IOptions<OwnerFeatureOptions> options, TimeProvider clock, ILogger<TaxiEveAlertJob> logger)
    : OwnerEveAlertJob(db, notifier, options, clock, logger)
{
    public override string Name => "owner.eve.taxi";

    protected override string Kind => ListingKinds.Taxi;

    // The plan the ride belongs to: a request booking, or a trip lead.
    protected override string TravellerColumns => "NULL::text AS \"ListingName\", COALESCE(b.\"TripId\", q.\"TripId\") AS \"TripId\"";

    protected override string TravellerJoins => $"""
        LEFT JOIN "TaxiBookings" b ON e."SourceType" = '{CalendarSourceTypes.TaxiBooking}' AND b."Id" = e."SourceId"
        LEFT JOIN "TripEnquiries" q ON e."SourceType" = '{CalendarSourceTypes.TaxiLead}' AND q."Id" = e."SourceId"
        """;

    protected override OwnerPush Build(Guid userId, EveEntry entry, DateOnly tomorrow)
        => TaxiDriverPushCopy.TripTomorrow(userId, entry.EntryId, tomorrow, entry.FromPlace);

    protected override InboxPushSpec BuildTraveller(EveEntry entry, DateOnly tomorrow)
        => InboxPushCopy.RideTomorrow(entry.TravellerUserId!.Value, entry.SourceType!, entry.SourceId!.Value, tomorrow, entry.FromPlace,
            entry.TripId, entry.SourceType == CalendarSourceTypes.TaxiBooking);
}

// Second pass at 21:00 IST for bookings made after the 18:00 run; the send-once keys drop the ones already sent.
public sealed class StayEveLateAlertJob(
    ApplicationDbContext db, IOwnerNotifier notifier, IOptions<OwnerFeatureOptions> options, TimeProvider clock, ILogger<StayEveAlertJob> logger)
    : StayEveAlertJob(db, notifier, options, clock, logger)
{
    public override string Name => "owner.eve.stay.late";

    public override TimeOnly? DailyAtIst => new TimeOnly(LateHour, 0);
}

public sealed class TaxiEveLateAlertJob(
    ApplicationDbContext db, IOwnerNotifier notifier, IOptions<OwnerFeatureOptions> options, TimeProvider clock, ILogger<TaxiEveAlertJob> logger)
    : TaxiEveAlertJob(db, notifier, options, clock, logger)
{
    public override string Name => "owner.eve.taxi.late";

    public override TimeOnly? DailyAtIst => new TimeOnly(LateHour, 0);
}
