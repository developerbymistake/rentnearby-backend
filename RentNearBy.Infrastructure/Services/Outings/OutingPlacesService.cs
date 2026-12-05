using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Outings;

// The flat place list of a plan. Read = owner and Joined members; write = owner, a plan only, under the trip row lock with
// PlacesVersion. Names, categories, points and images are snapshotted from the Atlas spot cache, never from the body.
public sealed class OutingPlacesService(
    ApplicationDbContext db, IOutingAccess access, IOutingPlacesReader places, ITripSpotCache spots, ISeekerLimits seekerLimits,
    IBuddyLiveHints hints, TimeProvider clock, ILogger<OutingPlacesService> logger, INoticeWriter? noticeWriter = null)
{
    private readonly INoticeWriter notices = noticeWriter ?? new NoticeWriter(db);
    private static readonly string LockSql = $"""
        SELECT t."Kind", t."State", t."LockedAt", t."HiddenByAdminAt", t."PlacesVersion", t."CityKey", t."DateMode",
               t."StartDate", t."EndDate"
        FROM "Trips" t
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me
        {OutingSql.RowLock}
        """;

    private const string BumpSql = """
        UPDATE "Trips" t SET "PlacesVersion" = t."PlacesVersion" + 1, "UpdatedAt" = now()
        WHERE t."Id" = @trip
        RETURNING t."PlacesVersion" AS "Value"
        """;

    private const string VersionSql = """SELECT t."PlacesVersion" AS "Value" FROM "Trips" t WHERE t."Id" = @trip""";

    private const string ClearSql = """DELETE FROM "TripPlaces" WHERE "TripId" = @trip""";

    public async Task<OutingResult<OutingPlacesDto>> GetAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        var role = await access.RoleAsync(me, tripId, ct);
        if (role is not (OutingRole.Owner or OutingRole.Joined)) return OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.TripNotFound);
        var version = (await db.Database.SqlQueryRaw<int>(VersionSql, Uuid("trip", tripId)).ToListAsync(ct)).FirstOrDefault();
        var list = await places.ReadAsync(tripId, ct);
        return OutingResult<OutingPlacesDto>.Success(ToDto(version, list));
    }

    public async Task<OutingResult<OutingPlacesDto>> PutAsync(Guid me, Guid tripId, PutPlacesRequest r, CancellationToken ct = default)
    {
        if (r.Places.Count > OutingLimits.MaxPlaces) return Invalid(OutingFields.FieldPlaces);
        if (r.Places.Any(p => string.IsNullOrWhiteSpace(p.SpotId) || p.SpotId.Length > OutingLimits.SpotIdMax)
            || r.Places.Select(p => p.SpotId).Distinct(StringComparer.Ordinal).Count() != r.Places.Count)
            return Invalid(OutingFields.FieldPlaces);

        // The city is read without a lock to fetch the spot cache outside the transaction; CityKey never changes.
        var cityKey = await db.Trips.AsNoTracking().Where(t => t.Id == tripId && t.OwnerUserId == me && t.State != OutingStates.Deleted)
            .Select(t => (long?)t.CityKey).FirstOrDefaultAsync(ct);
        if (cityKey is null) return OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.TripNotFound);
        CachedCitySpots? cached = null;
        if (r.Places.Count > 0)
        {
            cached = await spots.GetAsync(cityKey.Value, ct);
            if (cached is null) return OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.CityCatalogUnavailable);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        int version;
        bool changed;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(OutingService.LockTimeoutSql, ct);
            var row =(await db.Database.SqlQueryRaw<LockedRow>(LockSql, Uuid("trip", tripId), Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
            if (row is null || row.State == OutingStates.Deleted) return OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.TripNotFound);
            if (OutingWriteGate.Refusal(row.State, row.LockedAt, row.HiddenByAdminAt, isOwner: true) is { } gate)
                return OutingResult<OutingPlacesDto>.Fail(gate, await GateDataAsync(me, gate, row.Kind, ct));
            if (row.Kind != OutingKinds.Plan) return Invalid(OutingFields.FieldPlaces);
            if (row.PlacesVersion != r.Version)
                return OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.TripVersionConflict, new { version = row.PlacesVersion });

            var rows = new List<TripPlace>(r.Places.Count);
            var position = 0;
            foreach (var item in r.Places)
            {
                if (item.Day is { } day && !OutingClock.IsValidDay(day, row.DateMode, row.StartDate, row.EndDate))
                    return Invalid(OutingFields.FieldDay);
                var spot = cached!.Spots.Find(s => string.Equals(s.Id, item.SpotId, StringComparison.Ordinal));
                if (spot is null) return Invalid(OutingFields.FieldPlaces);
                rows.Add(Row(tripId, spot, ++position, item.Day, me, now));
            }

            var before = await db.TripPlaces.AsNoTracking().Where(p => p.TripId == tripId)
                .OrderBy(p => p.Position).ThenBy(p => p.Id)
                .Select(p => new { p.SpotId, p.DayNumber })
                .ToListAsync(ct);
            changed = !SameList(before.Select(p => (p.SpotId, p.DayNumber)), rows.Select(p => (p.SpotId, p.DayNumber)));

            await db.Database.ExecuteSqlRawAsync(ClearSql, [Uuid("trip", tripId)], ct);
            if (rows.Count > 0)
            {
                db.TripPlaces.AddRange(rows);
                await db.SaveChangesAsync(ct);
            }
            version = (await db.Database.SqlQueryRaw<int>(BumpSql, Uuid("trip", tripId)).ToListAsync(ct))[0];
            // The members are told only when a place or its day really changed.
            if (changed) await OutingMemberTell.TellAsync(db, notices, me, tripId, row.Kind, now, ct);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        if (changed) notices.Wake();
        await hints.PlanWatchersAsync(tripId, OutingLive.Places);
        logger.LogInformation("outing.places {UserId} {TripId} {Count}", me, tripId, r.Places.Count);
        return OutingResult<OutingPlacesDto>.Success(ToDto(version, await places.ReadAsync(tripId, ct)));
    }

    // The snapshot of one spot of the city as a place of the plan.
    internal static TripPlace Row(Guid tripId, TripSpotDto spot, int position, int? day, Guid me, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        TripId = tripId,
        SpotId = spot.Id,
        Name = Cut(spot.DisplayName ?? spot.Name, OutingLimits.PlaceNameMax),
        Category = Cut(spot.Category, OutingLimits.PlaceCategoryMax),
        Latitude = spot.Latitude,
        Longitude = spot.Longitude,
        ImageUrl = spot.ImageUrl is { Length: <= OutingLimits.PlaceImageUrlMax } image ? image : null,
        Position = (short)position,
        DayNumber = day is { } d ? (short)d : null,
        AddedByUserId = me,
        CreatedAt = now,
    };

    // Same places in the same order on the same days (names and pictures are catalogue snapshots, not a change of the plan).
    public static bool SameList(IEnumerable<(string SpotId, short? Day)> before, IEnumerable<(string SpotId, short? Day)> after)
        => before.SequenceEqual(after);

    public static OutingPlacesDto ToDto(int version, OutingPlaces list) => new()
    {
        Version = version,
        Items = list.All.Select(p => new OutingPlaceItemDto
        {
            SpotId = p.SpotId, Name = p.Name, Category = p.Category, Latitude = p.Latitude, Longitude = p.Longitude,
            ImageUrl = p.ImageUrl, Day = p.Day,
        }).ToList(),
    };

    private async Task<object?> GateDataAsync(Guid me, string gate, string kind, CancellationToken ct)
    {
        if (gate != SocialErrorTypes.ItemLockedByPlan) return null;
        return OutingLockRules.LockedData(kind, await seekerLimits.GetAsync(me, ct));
    }

    private static string Cut(string? text, int max)
    {
        var t = text ?? string.Empty;
        return t.Length <= max ? t : t[..max];
    }

    private static OutingResult<OutingPlacesDto> Invalid(string field)
        => OutingResult<OutingPlacesDto>.Fail(SocialErrorTypes.InvalidPlan, new { field });

    private sealed class LockedRow
    {
        public string Kind { get; set; } = OutingKinds.Plan;
        public string State { get; set; } = OutingStates.Active;
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public int PlacesVersion { get; set; }
        public long CityKey { get; set; }
        public string? DateMode { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
    }
}
