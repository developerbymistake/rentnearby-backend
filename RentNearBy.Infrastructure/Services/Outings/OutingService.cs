using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Outings;

// Ok = Value set; else ErrorType (+ Data). Created = 201 (a replay answers 200).
public sealed record OutingResult<T>(T? Value, string? ErrorType = null, object? ErrorData = null, bool Created = false)
{
    public bool Ok => ErrorType is null;

    public static OutingResult<T> Success(T value, bool created = false) => new(value, null, null, created);

    public static OutingResult<T> Fail(string type, object? data = null) => new(default, type, data);
}

// The create-time facts of the caller (one statement). Returning = a phone that deleted an account before.
public sealed class OutingCreatorHead
{
    public DateTime AccountCreatedAt { get; set; }
    public DateTime? HeldUntil { get; set; }
    public bool HasProfile { get; set; }
    public string? Gender { get; set; }
    public bool UnderReview { get; set; }
    public string FaceStatus { get; set; } = FaceStatuses.None;
    public bool Returning { get; set; }
    public int PublicPlans { get; set; }
    public int PublicEvents { get; set; }
    public int PublicRides { get; set; }

    public int Public(string kind) => kind switch
    {
        OutingKinds.Event => PublicEvents,
        OutingKinds.Ride => PublicRides,
        _ => PublicPlans,
    };

    public void SetPublic(string kind, int value)
    {
        if (kind == OutingKinds.Event) PublicEvents = value;
        else if (kind == OutingKinds.Ride) PublicRides = value;
        else PublicPlans = value;
    }
}

// Create, edit, delete and complete of a plan or event (the old TripHandlers.Create / Update / Delete and the public post
// create, moved and adapted). Only this service UPDATEs the non-counter columns of Trips; MemberCount is OutingSeats only.
public sealed class OutingService(
    ApplicationDbContext db, IUnitOfWork unitOfWork, ITripCityCatalog catalog, EventCityRule eventCity,
    IOutingLimitGuard limitGuard, ITripGroupChat groupChat, IOutingNotices notices, INoticeWriter noticeWriter,
    ITripEnquiryClosure closure, ISavedJourneyRepository journeys, IBuddyLiveHints hints, OutingReader reader, ISeekerLimits seekerLimits,
    TimeProvider clock, ILogger<OutingService> logger, ITripSpotCache spots, ITripMoneyGuard? moneyGuard = null,
    SocialAfterCommit? afterCommit = null)
{
    public const string ClientIdIndex = "ix_trips_owner_client";
    internal const string LockTimeoutSql = "SET LOCAL lock_timeout = '1s'";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // Public outings of one kind of the owner in the new-account window, tombstones included.
    private static string PublicCreatedCount(string owner, string kind) => $"""
        (SELECT count(*)::int FROM "Trips" t WHERE t."OwnerUserId" = {owner} AND t."Kind" = {kind} AND t."Visibility" = '{OutingVisibilities.Public}'
           AND t."CreatedAt" > now() - interval '{OutingLimits.NewAccountHours} hours')
        """;

    internal static readonly string HeadSql = $"""
        SELECT u."CreatedAt" AS "AccountCreatedAt", u."FriendRequestsHeldUntil" AS "HeldUntil",
               (p."UserId" IS NOT NULL) AS "HasProfile", p."Gender", (p."GenderReviewAt" IS NOT NULL) AS "UnderReview",
               u."FaceStatus",
               EXISTS (SELECT 1 FROM "DeletedAccountRecords" d WHERE d."PhoneNumber" = u."PhoneNumber") AS "Returning",
               {PublicCreatedCount("u.\"Id\"", $"'{OutingKinds.Plan}'")} AS "PublicPlans",
               {PublicCreatedCount("u.\"Id\"", $"'{OutingKinds.Event}'")} AS "PublicEvents",
               {PublicCreatedCount("u.\"Id\"", $"'{OutingKinds.Ride}'")} AS "PublicRides"
        FROM "Users" u
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE u."Id" = @me
        """;

    // Read again under the owner lock: the new-account brake is decided from this value.
    internal static readonly string PublicCreatedSql = $"""SELECT {PublicCreatedCount("@me", "@kind")} AS "Value" """;

    // Rolling 24 h creates per kind, tombstones included (they keep OwnerUserId). A phone that deleted its account and came
    // back also carries the creates stored on its deletion record until 24 h after that deletion (ARCH 5.20).
    internal static readonly string CreatesSql = $"""
        WITH {Friends.ReturningAccount.CarriedCreatesCte}
        SELECT (count(*) + COALESCE((SELECT sum(c."CreatesLast24h") FROM carried c), 0))::int AS "Used",
               LEAST(min(t."CreatedAt"), (SELECT min(c."DeletedAt") FROM carried c)) AS "Oldest"
        FROM "Trips" t
        WHERE t."OwnerUserId" = @me AND t."Kind" = @kind AND t."CreatedAt" > now() - interval '24 hours'
        """;

    private static readonly string EditSql = $"""
        UPDATE "Trips" t SET
          "Title" = COALESCE(@title, t."Title"),
          "About" = COALESCE(@about, t."About"),
          "Seats" = COALESCE(@seats, t."Seats"),
          "InviteLinkUses" = LEAST(t."InviteLinkUses", COALESCE(@seats, t."Seats")),
          "EventAt" = COALESCE(@eventAt, t."EventAt"),
          "StartDate" = COALESCE(@eventDate, t."StartDate"),
          "EndDate" = COALESCE(@eventDate, t."EndDate"),
          "EndsAt" = COALESCE(@endsAt, t."EndsAt"),
          "EditVersion" = t."EditVersion" + 1,
          "UpdatedAt" = now()
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND t."EditVersion" = @version AND {OutingSql.Writable("t")}
          AND t."EndsAt" > now() AND COALESCE(@seats, t."Seats") >= t."MemberCount"
        RETURNING t."EditVersion" AS "Value"
        """;

    // The state the refusal of an edit, a delete or a complete is decided from.
    private const string OwnRowSql = """
        SELECT t."State", t."Kind", t."DateMode", t."StartDate", t."EventAt", t."LockedAt", t."HiddenByAdminAt",
               t."EditVersion", t."MemberCount", t."CityKey", t."EndDate", t."Adults", t."Children", t."PlaceName",
               (t."EndsAt" > now()) AS "NotEnded"
        FROM "Trips" t
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me
        """;

    private static readonly string OwnRowLockedSql = OwnRowSql + " " + OutingSql.RowLock;

    private static readonly string TombstoneSql = $"""
        UPDATE "Trips" t SET "State" = '{OutingStates.Deleted}', "DeletedAt" = now(), "UpdatedAt" = now()
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND t."State" <> '{OutingStates.Deleted}' AND t."MemberCount" = 0
        """;

    private static readonly string CloseWaitingSql = $"""
        UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
        WHERE "TripId" = ANY(@trips) AND "Status" = '{JoinRequestStatuses.Waiting}'
        """;

    private static readonly string CancelInvitesSql = $"""
        UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Cancelled}', "EndedAt" = now(), "UpdatedAt" = now()
        WHERE "TripId" = @trip AND "Status" = '{TripMemberStatuses.Invited}'
        """;

    private static readonly string CompleteSql = $"""
        UPDATE "Trips" t SET "State" = '{OutingStates.Completed}', "CompletedAt" = now(), "UpdatedAt" = now()
        WHERE t."Id" = @trip AND t."OwnerUserId" = @me AND {OutingSql.Writable("t")}
        """;

    public async Task<OutingCreatorHead?> HeadAsync(Guid me, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<OutingCreatorHead>(HeadSql, Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();

    // ---------------------------------------------------------------------------------------------------------- create

    // The photo check gate of a create (the caller asks only while FACE_GATE is on): null = open, else 403 FaceVerifyRequired {state}.
    public Task<SocialSql.GuardFail?> FaceRefusalAsync(Guid me, OutingCreatorHead head, CancellationToken ct = default)
        => FaceGate.RefusalAsync(db, me, head.FaceStatus, ct);

    // Order (ARCHITECTURE J1): replay -> fields -> text -> profile and gender -> city -> brakes -> ONE transaction (lock timeout,
    // limit guard with its advisory lock, durable create cap, insert, chat room) -> commit -> hint.
    public async Task<OutingResult<OutingPageDto>> CreateAsync(Guid me, OutingCreatorHead head, CreateTripRequest r, CancellationToken ct = default)
    {
        var now = Now;
        var kind = OutingKinds.FromWire(r.Kind);
        var visibility = OutingVisibilities.FromWire(r.Visibility);
        if (r.ClientTripId == Guid.Empty) return Invalid(OutingFields.FieldClientTripId);
        if (kind is null) return Invalid(OutingFields.FieldKind);
        if (visibility is null) return Invalid(OutingFields.FieldVisibility);
        if (!OutingFields.IsValidJoinGender(r.JoinGender)) return Invalid(OutingFields.FieldJoinGender);
        if (!OutingFields.IsValidSeats(r.Seats)) return Invalid(OutingFields.FieldSeats);
        if (r.SpotId is { } spotId && (!OutingKinds.HasDestination(kind) || string.IsNullOrWhiteSpace(spotId) || spotId.Length > OutingLimits.SpotIdMax))
            return Invalid(OutingFields.FieldSpotId);

        var title = OutingFields.Title(r.Title);
        if (title.Error is { } te) return OutingResult<OutingPageDto>.Fail(te.ErrorType, te.Data);
        var about = OutingFields.About(r.About);
        if (about.Error is { } ae) return OutingResult<OutingPageDto>.Fail(ae.ErrorType, ae.Data);
        if (about.Value.Length == 0) return Invalid(OutingFields.FieldAbout);

        if (await ReplayAsync(me, r, kind, visibility, title.Value, ct) is { } replay) return replay;

        if (!head.HasProfile) return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.ProfileRequired);
        // Gender before Plus: a man never sees an upsell for women-only. The Plus check is the limit guard's.
        if (OutingGenderRule.Refusal(r.JoinGender!, head.UnderReview ? null : head.Gender, hasPlus: true) is { } g)
            return OutingResult<OutingPageDto>.Fail(g.ErrorType, new { joinGender = r.JoinGender, reason = g.Reason });

        var trip = new Trip
        {
            Id = Guid.NewGuid(),
            OwnerUserId = me,
            Kind = kind,
            State = OutingStates.Active,
            Visibility = visibility,
            JoinGender = r.JoinGender!,
            Title = title.Value,
            About = about.Value,
            Seats = (short)r.Seats,
            InviteCode = Guid.NewGuid(),
            InviteCodeExpiresAt = OutingClock.InviteCodeExpiresAt(now),
            ClientTripId = r.ClientTripId,
            EditVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        TripPlace? spotPlace = null;
        var placeError = kind switch
        {
            OutingKinds.Plan => await FillPlanAsync(trip, r, now, ct),
            OutingKinds.Ride => await FillRideAsync(trip, r, now, ct),
            _ => await FillEventAsync(trip, r, now, ct),
        };
        if (placeError is { } pe) return OutingResult<OutingPageDto>.Fail(pe.Type, pe.Data);
        if (r.SpotId is { } chosen)
        {
            var spot = await FillSpotAsync(trip, chosen, now, ct);
            if (spot.Error is { } se) return OutingResult<OutingPageDto>.Fail(se.Type, se.Data);
            spotPlace = spot.Place;
        }
        // An event already carries the district its city was checked in; a ride lies in the district of its meeting point.
        if (trip.Kind == OutingKinds.Plan)
            trip.DistrictId = await DistrictOfAsync(trip.Kind, trip.PlaceLatitude, trip.PlaceLongitude, trip.CityLatitude, trip.CityLongitude);
        else if (trip.Kind == OutingKinds.Ride)
            trip.DistrictId = await DistrictOfAsync(trip.Kind, trip.MeetLatitude, trip.MeetLongitude, trip.CityLatitude, trip.CityLongitude);

        // Early refusal from the head; the deciding check runs again under the owner lock (InsertAsync).
        if (visibility == OutingVisibilities.Public && PublicBrake(head, kind, now) is { } until)
            return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.SocialOnHold, new { until, retryAfterSeconds = RateLimitRetry.Seconds(until, now) });

        OutingResult<OutingPageDto>? refused;
        try
        {
            refused = await PgRetry.OnceAsync(c => InsertAsync(me, head, r, trip, spotPlace, c), ct, logger, () => db.ChangeTracker.Clear());
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ClientIdIndex })
        {
            db.ChangeTracker.Clear();
            if (await ReplayAsync(me, r, kind, visibility, title.Value, ct) is { } winner) return winner;
            throw;
        }
        if (refused is not null) return refused;

        logger.LogInformation("outing.create {UserId} {TripId} {Kind}", me, trip.Id, kind);
        await hints.PlanChangedAsync(null, OutingLive.Limits, [me]);
        return await AnswerAsync(me, trip.Id, created: true, ct);
    }

    // null = inserted; else the refusal, or the replay of a create that committed while this one waited (rolled back).
    // Under the owner lock: replay, new-account brake, limit guard, create cap, insert.
    private async Task<OutingResult<OutingPageDto>?> InsertAsync(
        Guid me, OutingCreatorHead head, CreateTripRequest r, Trip trip, TripPlace? spotPlace, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
        await OutingOwnerLock.TakeAsync(db, me, ct);
        if (await ReplayAsync(me, r, trip.Kind, trip.Visibility, trip.Title, ct) is { } replay) return replay;
        if (trip.Visibility == OutingVisibilities.Public)
        {
            var created = (await db.Database.SqlQueryRaw<int>(PublicCreatedSql, Uuid("me", me), Text("kind", trip.Kind)).ToListAsync(ct))[0];
            head.SetPublic(trip.Kind, created);
            if (PublicBrake(head, trip.Kind, Now) is { } until)
                return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.SocialOnHold, new { until, retryAfterSeconds = RateLimitRetry.Seconds(until, Now) });
        }
        if (await limitGuard.RefusalUnderLockAsync(me, trip.Kind, trip.JoinGender, ct) is { } limit)
            return OutingResult<OutingPageDto>.Fail(limit.ErrorType, limit.Data);
        var creates = (await db.Database.SqlQueryRaw<CreatesRow>(CreatesSql, Uuid("me", me), Text("kind", trip.Kind)).ToListAsync(ct))[0];
        if (creates.Used >= OutingLimits.CreatesPerDay)
        {
            var nextAllowedAt = Utc(creates.Oldest ?? Now).AddHours(24);
            return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.CreateLimit,
                new { nextAllowedAt, retryAfterSeconds = RateLimitRetry.Seconds(nextAllowedAt, Now) });
        }
        db.Trips.Add(trip);
        if (spotPlace is not null) db.TripPlaces.Add(spotPlace);
        await db.SaveChangesAsync(ct);
        await groupChat.OnOutingCreatedAsync(trip.Id, me, ct);
        await tx.CommitAsync(ct);
        return null;
    }

    private sealed class CreatesRow
    {
        public int Used { get; set; }
        public DateTime? Oldest { get; set; }
    }

    // A replay of the same create answers the stored row; a replay with a different body is refused.
    private async Task<OutingResult<OutingPageDto>?> ReplayAsync(Guid me, CreateTripRequest r, string kind, string visibility, string title, CancellationToken ct)
    {
        var stored = await db.Trips.AsNoTracking()
            .Where(t => t.OwnerUserId == me && t.ClientTripId == r.ClientTripId)
            .Select(t => new { t.Id, t.Kind, t.Visibility, t.JoinGender, t.Seats, t.Title, t.State })
            .FirstOrDefaultAsync(ct);
        if (stored is null) return null;
        if (stored.Kind != kind || stored.Visibility != visibility || stored.JoinGender != r.JoinGender || stored.Seats != r.Seats
            || stored.Title != title)
            return Invalid(OutingFields.FieldClientTripId);
        if (stored.State == OutingStates.Deleted) return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);
        return await AnswerAsync(me, stored.Id, created: false, ct);
    }

    private async Task<OutingResult<OutingPageDto>> AnswerAsync(Guid me, Guid tripId, bool created, CancellationToken ct)
        => await reader.PageAsync(me, tripId, ct) is { } page
            ? OutingResult<OutingPageDto>.Success(page, created)
            : OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);

    private async Task<(string Type, object? Data)?> FillPlanAsync(Trip trip, CreateTripRequest r, DateTime now, CancellationToken ct)
    {
        if (r.EventAt is not null || r.DevicePoint is not null) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });
        if (r.Meet is not null) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldMeet });
        var cityKey = r.CityKey ?? 0;
        if (cityKey <= 0) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldCityKey });
        var answer = DatesOf(r.When, now);
        if (answer.Error is { } dateError) return dateError;
        var dates = answer.Value;
        trip.DateMode = dates.Mode;
        trip.StartDate = dates.Start;
        trip.EndDate = dates.End;
        trip.WindowMonths = dates.Months;
        trip.WindowUntil = dates.Until;
        trip.EndsAt = dates.EndsAt;

        var (available, city) = await catalog.FindAsync(cityKey, ct);
        if (!available) return (SocialErrorTypes.CityCatalogUnavailable, null);
        if (city is null || city.Status != TripSpotStatuses.Ready) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldCityKey });
        SetCity(trip, city);
        return null;
    }

    // The plan is on one spot of its city: name and point from the server's spot list, and that spot is the first of its Places.
    private async Task<(TripPlace? Place, (string Type, object? Data)? Error)> FillSpotAsync(
        Trip trip, string spotId, DateTime now, CancellationToken ct)
    {
        var cached = await spots.GetAsync(trip.CityKey, ct);
        if (cached is null || cached.Status == TripSpotStatuses.NotReady) return (null, (SocialErrorTypes.CityCatalogUnavailable, null));
        var spot = cached.Spots.Find(s => string.Equals(s.Id, spotId, StringComparison.Ordinal));
        if (spot is null) return (null, (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldSpotId }));
        trip.PlaceName = Cut(spot.DisplayName ?? spot.Name, OutingLimits.PlaceNameMax);
        trip.PlaceRef = OutingFields.SpotRefPrefix + spot.Id;
        trip.PlaceLatitude = spot.Latitude;
        trip.PlaceLongitude = spot.Longitude;
        trip.PlacesVersion = 1;
        return (OutingPlacesService.Row(trip.Id, spot, position: 1, day: null, trip.OwnerUserId!.Value, now), null);
    }

    private async Task<(string Type, object? Data)?> FillEventAsync(Trip trip, CreateTripRequest r, DateTime now, CancellationToken ct)
    {
        if (r.When is not null) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldWhen });
        if (r.EventAt is not { } eventAt || !OutingClock.IsValidEventTime(eventAt.UtcDateTime, now))
            return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldEventAt });
        if (MeetFieldError(r.Meet) is { } meetError) return meetError;
        var lat = r.DevicePoint?.Latitude;
        var lng = r.DevicePoint?.Longitude;
        if (lat is null || lng is null || !OutingFields.IsValidCoordinates(lat.Value, lng.Value))
            return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });
        var cityKey = r.CityKey ?? 0;
        if (cityKey <= 0) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldCityKey });
        var answer = await eventCity.CheckAsync(lat.Value, lng.Value, cityKey, ct);
        if (answer.Error is { } error) return (error, null);
        var meet = r.Meet!;
        var pin = await eventCity.OfPointAsync(meet.Latitude!.Value, meet.Longitude!.Value, ct);
        if (pin.District?.Id != answer.DistrictId) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldMeet });
        SetCity(trip, answer.City!);
        SetVenue(trip, answer.City!);
        SetMeet(trip, meet);
        trip.DistrictId = answer.DistrictId;
        var at = eventAt.UtcDateTime;
        trip.EventAt = at;
        trip.StartDate = trip.EndDate = OutingClock.EventDate(at);
        trip.EndsAt = OutingClock.EndsAtEvent(at);
        return null;
    }

    // Ride: one start time as an event, the destination city as a plan (+ spot, filled by the caller), and the meeting point
    // of the phone (all India, no GPS proof). The pure checks run before the catalog lookup.
    private async Task<(string Type, object? Data)?> FillRideAsync(Trip trip, CreateTripRequest r, DateTime now, CancellationToken ct)
    {
        if (RideFieldError(r, now) is { } error) return error;
        var (available, city) = await catalog.FindAsync(r.CityKey!.Value, ct);
        if (!available) return (SocialErrorTypes.CityCatalogUnavailable, null);
        if (city is null || city.Status != TripSpotStatuses.Ready) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldCityKey });
        SetCity(trip, city);
        SetMeet(trip, r.Meet!);
        var at = r.EventAt!.Value.UtcDateTime;
        trip.EventAt = at;
        trip.StartDate = trip.EndDate = OutingClock.EventDate(at);
        trip.EndsAt = OutingClock.EndsAtEvent(at);
        return null;
    }

    // The ride fields of section 2.1, first failure wins. Null = valid.
    public static (string Type, object? Data)? RideFieldError(CreateTripRequest r, DateTime nowUtc)
    {
        if (r.When is not null) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldWhen });
        if (r.DevicePoint is not null) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });
        if (r.EventAt is not { } eventAt || !OutingClock.IsValidEventTime(eventAt.UtcDateTime, nowUtc))
            return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldEventAt });
        if (r.CityKey is not > 0) return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldCityKey });
        return MeetFieldError(r.Meet);
    }

    // The meeting place of a ride and an event. Null = valid.
    public static (string Type, object? Data)? MeetFieldError(MeetPointRequest? given)
    {
        if (given is not { } meet || !OutingFields.IsValidMeetPoint(meet.Latitude, meet.Longitude))
            return (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldMeet });
        if (OutingFields.MeetName(meet.Name).Error is { } ne) return (ne.ErrorType, ne.Data);
        if (OutingFields.MeetLandmark(meet.Landmark).Error is { } le) return (le.ErrorType, le.Data);
        return null;
    }

    private static void SetMeet(Trip trip, MeetPointRequest meet)
    {
        trip.MeetName = OutingFields.MeetName(meet.Name).Value;
        trip.MeetDetail = OutingFields.MeetDetail(meet.Detail);
        trip.MeetLandmark = OutingFields.MeetLandmark(meet.Landmark).Value;
        trip.MeetLatitude = meet.Latitude;
        trip.MeetLongitude = meet.Longitude;
    }

    private static void SetCity(Trip trip, TripCityInfo city)
    {
        trip.CityKey = city.CityKey;
        trip.CityName = Cut(city.Name, OutingLimits.CityNameMax);
        trip.StateName = string.IsNullOrWhiteSpace(city.StateName) ? null : Cut(city.StateName, OutingLimits.StateNameMax);
        trip.CityLatitude = city.Latitude;
        trip.CityLongitude = city.Longitude;
    }

    // The city is the venue: its catalog name and centre, never a name or a point of the client.
    private static void SetVenue(Trip trip, TripCityInfo city)
    {
        trip.PlaceName = Cut(city.Name, OutingLimits.PlaceNameMax);
        trip.PlaceDetail = null;
        trip.PlaceRef = Cut($"city:{city.CityKey}", OutingLimits.PlaceRefMax);
        trip.PlaceLatitude = city.Latitude;
        trip.PlaceLongitude = city.Longitude;
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    public readonly record struct PlanDates(string Mode, DateOnly? Start, DateOnly? End, short? Months, DateOnly? Until, DateTime EndsAt);

    public sealed record PlanDatesAnswer(PlanDates? Dates, (string Type, object? Data)? Error)
    {
        public PlanDates Value => Dates!.Value;
    }

    // Exact: start today..+365 IST, 0..5 nights. Rough: 1..6 months from today (IST).
    public static PlanDatesAnswer DatesOf(WhenRequest? when, DateTime nowUtc)
    {
        var mode = OutingDateModes.FromWire(when?.Mode);
        if (when is null || mode is null) return new PlanDatesAnswer(null, (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldWhen }));
        var today = IstTime.TodayIst(nowUtc);
        if (mode == OutingDateModes.Exact)
        {
            if (when.Months is not null || when.StartDate is not { } s || when.EndDate is not { } e)
                return new PlanDatesAnswer(null, (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldWhen }));
            if (OutingClock.Nights(s, e) > OutingLimits.MaxNights) return new PlanDatesAnswer(null, (SocialErrorTypes.TripTooLong, null));
            if (!OutingClock.IsValidExactRange(s, e, today)) return new PlanDatesAnswer(null, (SocialErrorTypes.TripDatesInvalid, null));
            return new PlanDatesAnswer(new PlanDates(mode, s, e, null, null, OutingClock.EndsAtExact(e)), null);
        }
        if (when.StartDate is not null || when.EndDate is not null || when.Months is not { } months || !OutingClock.IsValidWindow(months))
            return new PlanDatesAnswer(null, (SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldWhen }));
        var until = OutingClock.WindowUntil(today, months);
        return new PlanDatesAnswer(new PlanDates(mode, null, null, (short)months, until, OutingClock.EndsAtRough(until)), null);
    }

    // New account (first 24 h): one public outing of each kind; returning account (48 h): none; a held account: none. Null = allowed.
    public static DateTime? PublicBrake(OutingCreatorHead head, string kind, DateTime nowUtc)
    {
        if (head.HeldUntil is { } held && Utc(held) > nowUtc) return Utc(held);
        var created = Utc(head.AccountCreatedAt);
        if (head.Returning && nowUtc - created < OutingLimits.ReturningAccountFor) return created + OutingLimits.ReturningAccountFor;
        if (nowUtc - created < OutingLimits.NewAccountFor && head.Public(kind) >= OutingLimits.NewAccountPublicOutings)
            return created + OutingLimits.NewAccountFor;
        return null;
    }

    private static OutingResult<OutingPageDto> Invalid(string field)
        => OutingResult<OutingPageDto>.Fail(SocialErrorTypes.InvalidPlan, new { field });

    // ------------------------------------------------------------------------------------------------------------ edit

    // Title, about, seats; for an event and a ride also the time. Never kind, visibility, join gender, city or venue.
    // Version = EditVersion (lost-update guard).
    public async Task<OutingResult<OutingPageDto>> UpdateAsync(Guid me, Guid tripId, UpdateTripRequest r, CancellationToken ct = default)
    {
        var now = Now;
        string? title = null, about = null;
        if (r.Title is not null)
        {
            var t = OutingFields.Title(r.Title);
            if (t.Error is { } te) return OutingResult<OutingPageDto>.Fail(te.ErrorType, te.Data);
            title = t.Value;
        }
        if (r.About is not null)
        {
            var a = OutingFields.About(r.About);
            if (a.Error is { } ae) return OutingResult<OutingPageDto>.Fail(ae.ErrorType, ae.Data);
            if (a.Value.Length == 0) return Invalid(OutingFields.FieldAbout);
            about = a.Value;
        }
        if (r.Seats is { } seats && !OutingFields.IsValidSeats(seats)) return Invalid(OutingFields.FieldSeats);

        var own = await OwnRowAsync(me, tripId, lockRow: false, ct);
        if (own is null || own.State == OutingStates.Deleted) return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);
        if (EditGate(own) is { } gate) return OutingResult<OutingPageDto>.Fail(gate, await GateDataAsync(me, gate, own, ct));

        DateTime? eventAt = null;
        if (r.EventAt is { } at)
        {
            if (!OutingKinds.IsTimed(own.Kind) || !OutingClock.IsValidEventTime(at.UtcDateTime, now)) return Invalid(OutingFields.FieldEventAt);
            eventAt = at.UtcDateTime;

            var planLock = await TripPlanLockReader.ReadAsync(db, tripId, ct);
            var stored = new PlanLockFacts(own.CityKey, own.StartDate, own.EndDate, own.DateMode, own.Adults, own.Children, Utc(own.EventAt), own.PlaceName);
            if (TripPlanLock.UpdateRefusal(planLock.Reason, planLock.RequestId, stored, stored with { EventAt = eventAt }, planLock.EnquiryId) is { } locked)
                return OutingResult<OutingPageDto>.Fail(locked.ErrorType, locked.Data);
        }

        var tellMembers = eventAt is not null;
        IReadOnlyList<Guid> closed = [];
        IReadOnlyList<TripClosurePush> stayPushes = [];
        var daysMoved = false;
        int? newVersion;
        afterCommit?.Clear();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            DateOnly? movedDay = null;
            if (eventAt is { } newAt)
            {
                // Under the trip row lock a taxi request or a stay booked after the early check is seen (TripTravelHandlers).
                var lockedOwn = await OwnRowAsync(me, tripId, lockRow: true, ct);
                if (lockedOwn is null || lockedOwn.State == OutingStates.Deleted)
                {
                    await tx.RollbackAsync(ct);
                    return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);
                }
                var planLockNow = await TripPlanLockReader.ReadAsync(db, tripId, ct);
                var storedNow = new PlanLockFacts(lockedOwn.CityKey, lockedOwn.StartDate, lockedOwn.EndDate, lockedOwn.DateMode,
                    lockedOwn.Adults, lockedOwn.Children, Utc(lockedOwn.EventAt), lockedOwn.PlaceName);
                if (TripPlanLock.UpdateRefusal(planLockNow.Reason, planLockNow.RequestId, storedNow, storedNow with { EventAt = newAt }, planLockNow.EnquiryId) is { } lockedNow)
                {
                    await tx.RollbackAsync(ct);
                    return OutingResult<OutingPageDto>.Fail(lockedNow.ErrorType, lockedNow.Data);
                }
                var newDay = OutingClock.EventDate(newAt);
                if (lockedOwn.Kind == OutingKinds.Ride && newDay != lockedOwn.StartDate) movedDay = newDay;
            }
            var rows = await db.Database.SqlQueryRaw<int>(EditSql,
                Uuid("trip", tripId), Uuid("me", me), Int("version", r.Version),
                NullText("title", title), NullText("about", about), NullShort("seats", r.Seats),
                NullAt("eventAt", eventAt), NullDate("eventDate", eventAt is { } e1 ? OutingClock.EventDate(e1) : null),
                NullAt("endsAt", eventAt is { } e2 ? OutingClock.EndsAtEvent(e2) : null))
                .ToListAsync(ct);
            newVersion = rows.Count == 0 ? null : rows[0];
            if (newVersion is null)
            {
                await tx.RollbackAsync(ct);
                return await EditRefusalAsync(me, tripId, r, ct);
            }
            await groupChat.OnOutingChangedAsync(tripId, ct);
            // A ride's one stay night follows its day: open asks of the old night close (plan date edit rule).
            if (movedDay is { } day)
            {
                stayPushes = await closure.OnTripDatesMovedAsync(tripId, me, day, day.AddDays(OutingLimits.RideStayNights));
                daysMoved = true;
            }
            // An edit that leaves no seat closes the waiting requests.
            if (r.Seats is not null) closed = await OutingSeatsFull.CloseWaitingAsync(db, noticeWriter, tripId, Guid.Empty, ct);
            if (tellMembers) await OutingMemberTell.TellAsync(db, noticeWriter, me, tripId, own.Kind, now, ct);
            await tx.CommitAsync(ct);
        }
        if (afterCommit is not null) await afterCommit.FlushAsync(ct);
        if (daysMoved) await closure.AfterCommitAsync(stayPushes);
        if (tellMembers || closed.Count > 0) noticeWriter.Wake();
        if (closed.Count > 0)
        {
            await hints.PlanChangedAsync(tripId, OutingLive.Requests, [me, .. closed]);
            await hints.PlanChangedAsync(null, OutingLive.Limits, [.. closed]);
        }
        await hints.PlanWatchersAsync(tripId, OutingLive.Page);
        logger.LogInformation("outing.update {UserId} {TripId} {Version}", me, tripId, newVersion);
        return await AnswerAsync(me, tripId, created: false, ct);
    }

    // Why the conditional UPDATE matched nothing, read after the rollback.
    private async Task<OutingResult<OutingPageDto>> EditRefusalAsync(Guid me, Guid tripId, UpdateTripRequest r, CancellationToken ct)
    {
        var own = await OwnRowAsync(me, tripId, lockRow: false, ct);
        if (own is null || own.State == OutingStates.Deleted) return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);
        if (EditGate(own) is { } gate) return OutingResult<OutingPageDto>.Fail(gate, await GateDataAsync(me, gate, own, ct));
        if (own.EditVersion != r.Version)
            return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripVersionConflict, new { version = own.EditVersion });
        if (r.Seats is { } s && s < own.MemberCount)
            return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.SeatsBelowJoined, new { joined = (int)own.MemberCount });
        return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripVersionConflict, new { version = own.EditVersion });
    }

    // An ended row the sweep has not completed yet is refused like join, invite and accept (TripCompleted).
    private static string? EditGate(OwnRow own)
        => own.HiddenByAdminAt is null && own.State == OutingStates.Active && !own.NotEnded
            ? SocialErrorTypes.TripCompleted
            : OutingWriteGate.Refusal(own.State, own.LockedAt, own.HiddenByAdminAt, isOwner: true);

    // ItemLockedByPlan carries {kind, canUpgrade, planState, lockReason} for the owner; the other refusals carry no data.
    private async Task<object?> GateDataAsync(Guid me, string gate, OwnRow own, CancellationToken ct)
    {
        if (gate != SocialErrorTypes.ItemLockedByPlan) return null;
        return OutingLockRules.LockedData(own.Kind, await seekerLimits.GetAsync(me, ct));
    }

    // ---------------------------------------------------------------------------------------------------------- delete

    // Owner only, and only while nobody else is in (RemoveMembersFirst {count}). The row stays as a tombstone (State D,
    // MemberCount 0): Waiting requests close, pending invites end, the room closes, notices of the outing are neutralised.
    // Allowed while locked or hidden. Never calls the lock reconcile (locks are sticky).
    public async Task<OutingResult<bool>> DeleteAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        IReadOnlyList<TripClosurePush> pushes;
        afterCommit?.Clear();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            var own = await OwnRowAsync(me, tripId, lockRow: true, ct);
            if (own is null || own.State == OutingStates.Deleted) return OutingResult<bool>.Fail(SocialErrorTypes.TripNotFound);
            if (PostLockRules.DeleteRefusal(own.MemberCount) is { } members) return OutingResult<bool>.Fail(members.ErrorType, members.Data);
            var planLock = await TripPlanLockReader.ReadAsync(db, tripId, ct);
            if (TripPlanLock.DeleteRefusal(planLock.Reason, planLock.RequestId, planLock.EnquiryId) is { } locked)
                return OutingResult<bool>.Fail(locked.ErrorType, locked.Data);
            if (moneyGuard is not null && (await moneyGuard.GetOpenPaymentsAsync(tripId, ct)) is { Count: > 0 } open)
                return OutingResult<bool>.Fail(BuddyErrorTypes.TripHasOpenBalances,
                    new { openPayments = open.Select(o => new { from = o.From, to = o.To, amount = o.Amount, state = o.State }).ToList() });

            pushes = await closure.OnTripDeletedAsync(tripId);
            await journeys.UnlinkTripAsync(tripId);
            var done = await db.Database.ExecuteSqlRawAsync(TombstoneSql, [Uuid("trip", tripId), Uuid("me", me)], ct);
            if (done == 0) return OutingResult<bool>.Fail(SocialErrorTypes.TripNotFound);
            await db.Database.ExecuteSqlRawAsync(CloseWaitingSql, [Uuids("trips", [tripId])], ct);
            await db.Database.ExecuteSqlRawAsync(CancelInvitesSql, [Uuid("trip", tripId)], ct);
            await groupChat.OnOutingDeletedAsync(tripId, ct);
            await ExpenseRequestCleanup.DropForTripsAsync(db, [tripId], ct);
            await notices.NeutraliseAsync(null, tripId, ct);
            await tx.CommitAsync(ct);
        }
        if (afterCommit is not null) await afterCommit.FlushAsync(ct);
        await closure.AfterCommitAsync(pushes);
        await hints.PlanChangedAsync(null, OutingLive.Limits, [me]);
        logger.LogInformation("outing.delete {UserId} {TripId}", me, tripId);
        return OutingResult<bool>.Success(true);
    }

    // -------------------------------------------------------------------------------------------------------- complete

    // Owner "complete": after the start day of an exact plan, after the event time; never a rough plan (TripNotStarted).
    // A completed outing answers 200 again (idempotent). Never calls the lock reconcile.
    public async Task<OutingResult<OutingPageDto>> CompleteAsync(Guid me, Guid tripId, CancellationToken ct = default)
    {
        // A deadlock with the lock reconcile (Users then Trips) is retried once, never answered 500.
        if (await PgRetry.OnceAsync(db, c => CompleteInTxAsync(me, tripId, Now, c), ct, logger) is { } answer) return answer;
        if (afterCommit is not null) await afterCommit.FlushAsync(ct);
        await hints.PlanWatchersAsync(tripId, OutingLive.Page);
        await hints.PlanChangedAsync(null, OutingLive.Limits, [me]);
        logger.LogInformation("outing.complete {UserId} {TripId}", me, tripId);
        return await AnswerAsync(me, tripId, created: false, ct);
    }

    // null = completed now; else the answer (a refusal, or the page of an outing completed before).
    private async Task<OutingResult<OutingPageDto>?> CompleteInTxAsync(Guid me, Guid tripId, DateTime now, CancellationToken ct)
    {
        afterCommit?.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
        var own = await OwnRowAsync(me, tripId, lockRow: true, ct);
        if (own is null || own.State == OutingStates.Deleted) return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotFound);
        if (own.State == OutingStates.Completed)
        {
            await tx.RollbackAsync(ct);
            return await AnswerAsync(me, tripId, created: false, ct);
        }
        if (OutingWriteGate.Refusal(own.State, own.LockedAt, own.HiddenByAdminAt, isOwner: true) is { } gate)
            return OutingResult<OutingPageDto>.Fail(gate, await GateDataAsync(me, gate, own, ct));
        if (!OutingClock.CanComplete(own.Kind, own.DateMode, own.StartDate, Utc(own.EventAt), now))
            return OutingResult<OutingPageDto>.Fail(SocialErrorTypes.TripNotStarted);
        await db.Database.ExecuteSqlRawAsync(CompleteSql, [Uuid("trip", tripId), Uuid("me", me)], ct);
        await db.Database.ExecuteSqlRawAsync(CloseWaitingSql, [Uuids("trips", [tripId])], ct);
        await TripCompletionCounter.CountCompletedTripInTxAsync(db, tripId, IstTime.TodayIst(now), ct);
        await groupChat.OnOutingChangedAsync(tripId, ct);
        await tx.CommitAsync(ct);
        return null;
    }

    // ---------------------------------------------------------------------------------------------------------- shared

    private async Task<OwnRow?> OwnRowAsync(Guid me, Guid tripId, bool lockRow, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<OwnRow>(lockRow ? OwnRowLockedSql : OwnRowSql, Uuid("trip", tripId), Uuid("me", me))
            .ToListAsync(ct)).FirstOrDefault();

    private sealed class OwnRow
    {
        public string State { get; set; } = OutingStates.Active;
        public string Kind { get; set; } = OutingKinds.Plan;
        public string? DateMode { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateTime? EventAt { get; set; }
        public DateTime? LockedAt { get; set; }
        public DateTime? HiddenByAdminAt { get; set; }
        public int EditVersion { get; set; }
        public short MemberCount { get; set; }
        public long CityKey { get; set; }
        public DateOnly? EndDate { get; set; }
        public short? Adults { get; set; }
        public short? Children { get; set; }
        public string? PlaceName { get; set; }
        public bool NotEnded { get; set; }
    }

    private Task<Guid?> DistrictOfAsync(string kind, double? placeLat, double? placeLng, double cityLat, double cityLng)
        => ResolveDistrictAsync(unitOfWork.Districts.FindActiveContainingAsync, kind, placeLat, placeLng, cityLat, cityLng);

    // Z24: an event lies in the district of its venue; the city centre is the fallback (no venue point, or a venue in no
    // active district) and the only point of a plan. A ride: the district of its meeting point (placeLat / placeLng), never the
    // destination; outside every active district = null.
    internal static async Task<Guid?> ResolveDistrictAsync(
        Func<double, double, Task<Guid?>> find, string kind, double? placeLat, double? placeLng, double cityLat, double cityLng)
    {
        if (kind == OutingKinds.Ride)
            return placeLat is { } mLat && placeLng is { } mLng ? await find(mLat, mLng) : null;
        if (kind == OutingKinds.Event && placeLat is { } lat && placeLng is { } lng && await find(lat, lng) is { } venue)
            return venue;
        return await find(cityLat, cityLng);
    }
}
