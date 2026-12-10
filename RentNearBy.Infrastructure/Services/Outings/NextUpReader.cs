using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Outings;

// GET /trips/next-up, the Home card (trip reminders contract section 4). Per user, never cached. Bounded: one trips statement
// with limits, then one enquiry and one taxi statement for the owned rows, and the travellers and the ledger's three
// statements for the ended ones. No statement count grows with the number of trips or members.
public sealed class NextUpReader(ApplicationDbContext db, ITripAccess access, ITripLedger ledger, TimeProvider clock)
{
    private static readonly string Columns = $"""
        b."Id" AS "TripId", b."Kind", b.own AS "IsOwner", b."Title", b."CityName", b."CityLatitude", b."CityLongitude",
        b."StartDate", b."EndDate", b."EventAt", b."State", b."CompletedAt", b."MemberCount", b."Visibility", b.former AS "IsFormer",
        CASE WHEN b.own THEN
          (SELECT count(*)::int FROM "TripJoinRequests" r JOIN "Users" wu ON wu."Id" = r."RequesterId" AND wu."IsActive"
           WHERE r."TripId" = b."Id" AND r."Status" = '{JoinRequestStatuses.Waiting}'
             AND NOT {SocialSql.BlockedEitherWay("@me", "r.\"RequesterId\"")}) END AS "JoinRequests"
        """;

    private static readonly string HeldRide =
        $"b.\"Kind\" = '{OutingKinds.Ride}' AND b.\"State\" = '{OutingStates.Active}' AND b.\"StartDate\" >= @rideFrom"
        + " AND EXISTS (SELECT 1 FROM \"TripEnquiries\" e WHERE e.\"TripId\" = b.\"Id\""
        + $" AND e.\"Kind\" = '{TripEnquiryKinds.Stay}' AND e.\"Status\" IN ('{TripEnquiryStatuses.ConfirmedByBoth}', '{TripEnquiryStatuses.BookedByTraveller}'))";

    // Own and joined trips that are open or were completed lately (old ones are dropped before the per row checks). A member
    // needs an active owner and no block with him.
    internal static readonly string TripsSql = $"""
        WITH mine AS (
          SELECT t."Id" AS id, TRUE AS own, FALSE AS former FROM "Trips" t
          WHERE t."OwnerUserId" = @me AND t."State" = '{OutingStates.Active}'
          UNION ALL
          SELECT t."Id", TRUE, FALSE FROM "Trips" t
          WHERE t."OwnerUserId" = @me AND t."State" = '{OutingStates.Completed}' AND t."CompletedAt" >= @recent
          UNION ALL
          SELECT m."TripId", FALSE, m."Status" <> '{TripMemberStatuses.Joined}' FROM "TripMembers" m
          WHERE m."UserId" = @me AND m."Status" IN ('{TripMemberStatuses.Joined}', '{TripMemberStatuses.Left}', '{TripMemberStatuses.Removed}')
        ), b AS (
          SELECT t.*, x.own, x.former FROM mine x
          JOIN "Trips" t ON t."Id" = x.id
          WHERE (t."State" = '{OutingStates.Active}' OR (t."State" = '{OutingStates.Completed}' AND t."CompletedAt" >= @recent))
            AND t."LockedAt" IS NULL AND t."HiddenByAdminAt" IS NULL
            AND (x.own OR (t."OwnerUserId" <> @me
              AND EXISTS (SELECT 1 FROM "Users" o WHERE o."Id" = t."OwnerUserId" AND {SocialSql.ActiveSeeker("o")})
              AND NOT {SocialSql.BlockedEitherWay("@me", "t.\"OwnerUserId\"")}))
        ), live AS (
          SELECT {Columns},
            CASE WHEN b."StartDate" > @today THEN '{NextUpPhases.Upcoming}' ELSE '{NextUpPhases.Running}' END AS "Phase"
          FROM b
          WHERE NOT b.former AND b."State" = '{OutingStates.Active}' AND b."StartDate" <= @horizon
            AND ((b."Kind" = '{OutingKinds.Plan}' AND b."DateMode" = '{OutingDateModes.Exact}' AND b."EndDate" >= @today)
              OR (b."Kind" = '{OutingKinds.Event}' AND b."StartDate" >= @today)
              OR (b."Kind" = '{OutingKinds.Ride}' AND b."StartDate" >= @today)
              OR ({HeldRide}))
          ORDER BY (b."StartDate" > @today), b."StartDate", b."EventAt", b."Id"
          LIMIT {NextUpRules.MaxItems}
        ), done AS (
          SELECT {Columns}, '{NextUpPhases.Ended}' AS "Phase"
          FROM b
          JOIN "TripExpenseState" st ON st."TripId" = b."Id" AND st."ExpenseCount" > 0
            AND (st."OpenPayments" > 0 OR st."SaidPaidCount" > 0)
          WHERE b."Kind" <> '{OutingKinds.Event}' AND (b."State" = '{OutingStates.Completed}' OR b."EndDate" < @today)
            AND COALESCE(b."EndDate", (b."CompletedAt" AT TIME ZONE 'Asia/Kolkata')::date) >= @endedFrom
            AND NOT ({HeldRide})
          ORDER BY COALESCE(b."EndDate", (b."CompletedAt" AT TIME ZONE 'Asia/Kolkata')::date) DESC, b."Id"
          LIMIT {NextUpRules.EndedCandidates}
        )
        SELECT * FROM live
        UNION ALL
        SELECT * FROM done
        """;

    // A trip completed early can end later than it was completed; no plan is longer than this.
    private const int CompletedLookBackDays = 60;

    public async Task<NextUpDto> ReadAsync(Guid me, CancellationToken ct = default)
    {
        var today = IstTime.TodayIst(clock.GetUtcNow().UtcDateTime);
        var rows = await db.Database.SqlQueryRaw<Row>(TripsSql,
            Uuid("me", me), Date("today", today), Date("horizon", today.AddDays(TripArrangeRules.ShowDays)),
            Date("endedFrom", today.AddDays(-NextUpRules.EndedDays)),
            At("recent", IstTime.IstMidnightUtc(today.AddDays(-CompletedLookBackDays))),
            Date("rideFrom", today.AddDays(-OutingLimits.RideStayNights))).ToListAsync(ct);
        if (rows.Count == 0) return new NextUpDto { AsOf = today };

        // Stay and taxi: the owner's own data, for his rows that have not ended.
        var owned = rows.Where(r => r.IsOwner && r.Phase != NextUpPhases.Ended).ToList();
        var enquiries = (await new TripEnquiryRepository(db).GetByTripsAsync(owned.Select(r => r.TripId).ToList()))
            .Where(e => e.TripId != null && e.TravellerUserId == me)
            .ToLookup(e => e.TripId!.Value);
        var taxis = await TripTaxiRequestReads.ReadManyAsync(db,
            owned.Select(r => new Trip { Id = r.TripId, OwnerUserId = me }).ToList(), ct);

        // One read of the travellers for the faces of every row and the money of the ended ones.
        var travellers = await access.GetTravellersManyAsync(rows.Select(r => r.TripId).ToList(), ct);
        var blocked = await BlockedAsync(me, travellers.Values.SelectMany(x => x).Select(t => t.UserId).Where(id => id != me).Distinct().ToArray(), ct);
        var money = await MoneyAsync(me, rows.Where(r => r.Phase == NextUpPhases.Ended).ToList(), travellers, today, ct);

        var items = new List<NextUpItemDto>(rows.Count);
        foreach (var r in rows)
        {
            var ended = r.Phase == NextUpPhases.Ended;
            TripMoneyStateDto? mine = null;
            // Settled for me: nothing to show on Home.
            if (ended && !money.TryGetValue(r.TripId, out mine)) continue;
            var item = Item(r, today);
            item.Money = mine;
            item.Going = NextUpRules.Faces(travellers.GetValueOrDefault(r.TripId) ?? [], blocked);
            if (r.IsOwner && !ended)
            {
                var own = enquiries[r.TripId].ToList();
                var request = taxis.GetValueOrDefault(r.TripId);
                item.JoinRequests = r.JoinRequests ?? 0;
                Arrange(item, r.Kind, own, request);
            }
            items.Add(item);
        }
        return new NextUpDto { AsOf = today, Items = NextUpRules.Order(items) };
    }

    // trip id -> my open money. A trip that is settled for me is absent.
    private async Task<Dictionary<Guid, TripMoneyStateDto>> MoneyAsync(
        Guid me, IReadOnlyList<Row> ended, IReadOnlyDictionary<Guid, IReadOnlyList<TripTraveller>> travellers, DateOnly today,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, TripMoneyStateDto>();
        if (ended.Count == 0) return result;
        // Same order as the settle up screen (owner, then travellers by join time, former ones too), so the amounts agree.
        var orders = ended.ToDictionary(r => r.TripId,
            r => (IReadOnlyList<Guid>)MoneyPeople.CanonicalOrder(travellers.GetValueOrDefault(r.TripId) ?? [], []));
        var snapshots = await ledger.LoadManyAsync(orders, ct);
        foreach (var r in ended)
        {
            var standing = MoneyStateRules.Of(snapshots[r.TripId], me);
            if (!standing.IsOpen) continue;
            var names = (travellers.GetValueOrDefault(r.TripId) ?? []).GroupBy(t => t.UserId).ToDictionary(g => g.Key, g => g.First().Name);
            var frozen = TripExpenseRules.Frozen(r.EndDate, r.CompletedAt, today);
            result[r.TripId] = MoneyStateRules.Dto(standing, names, frozen, r.IsOwner && !frozen);
        }
        return result;
    }

    // The people of the rows with a block between them and me, either way.
    private async Task<HashSet<Guid>> BlockedAsync(Guid me, Guid[] others, CancellationToken ct)
    {
        if (others.Length == 0) return [];
        var rows = await db.Database.SqlQueryRaw<Guid>(BlockedSql, Uuid("me", me),
            new NpgsqlParameter("others", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = others }).ToListAsync(ct);
        return [.. rows];
    }

    private static readonly string BlockedSql =
        $"SELECT o.id AS \"Value\" FROM unnest(@others) AS o(id) WHERE {SocialSql.BlockedEitherWay("@me", "o.id")}";

    // Stay for a plan and a ride; taxi for a plan and an event; a ride never has a taxi part (no taxi on a bike ride).
    internal static void Arrange(NextUpItemDto item, string kind, IReadOnlyList<TripEnquiry> own, TripTaxiRequestSummary? request)
    {
        var ride = kind == OutingKinds.Ride;
        item.CanRequestTaxi = !ride && TripArrangeRules.CanRequestTaxi(item.GoingCount, request?.IsActive == true);
        if (OutingKinds.HasDestination(kind)) item.Stay = NextUpRules.Part(TripArrangeRules.Stay(own));
        item.Taxi = ride ? null : NextUpRules.Part(TripArrangeRules.Taxi(own, request));
    }

    private static NextUpItemDto Item(Row r, DateOnly today)
    {
        var item = new NextUpItemDto
        {
            TripId = r.TripId,
            Kind = OutingKinds.ToWire(r.Kind),
            Role = r.IsOwner ? NextUpRoles.Owner : NextUpRoles.Member,
            Phase = r.Phase,
            Title = r.Title,
            CityName = r.CityName,
            Latitude = r.CityLatitude,
            Longitude = r.CityLongitude,
            StartDate = r.StartDate,
            EndDate = r.EndDate,
            EventAt = OutingKinds.IsTimed(r.Kind) && r.EventAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            GoingCount = OutingFields.GoingCount(r.MemberCount),
            Visibility = OutingVisibilities.ToWire(r.Visibility),
            Former = r.IsFormer,
        };
        NextUpRules.Days(item, today);
        return item;
    }

    private sealed class Row
    {
        public Guid TripId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public bool IsOwner { get; set; }
        public string Phase { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string CityName { get; set; } = string.Empty;
        public double CityLatitude { get; set; }
        public double CityLongitude { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public DateTime? EventAt { get; set; }
        public string State { get; set; } = string.Empty;
        public DateTime? CompletedAt { get; set; }
        public short MemberCount { get; set; }
        public int? JoinRequests { get; set; }
        public string Visibility { get; set; } = string.Empty;
        public bool IsFormer { get; set; }
    }
}
