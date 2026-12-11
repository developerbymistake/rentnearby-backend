using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Photos;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

public sealed record ProfileBuild(UserProfile? Profile, string? ErrorType, object? ErrorData);

// Own profile (/social/me), onboarding, edit, privacy and notification switches, the other-person profile, event city,
// Plus badge and the admin identity correction.
public sealed class SocialProfileService(
    ApplicationDbContext db, ISeekerLimits seekerLimits, IOutingLimitFacts facts, IOutingLockReconcile locks,
    IFriendRelationReader relations, IProfileViewRecorder views, IReturningAccount returning, ICityResolver cities,
    IOwnDistrict ownDistrict, PlusPlans plusPlans, TimeProvider clock, ILogger<SocialProfileService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // The onboarding body as a UserProfile row (new and existing accounts share it). Gender and birth saved on the account win
    // over the body's (account creation requires them, the app sends none here); neither = InvalidProfile{gender / birth}.
    // Under 18 = Under18, nothing stored. About and languages are optional.
    public static ProfileBuild Build(Guid userId, SocialOnboardingRequest r, DateOnly todayIst, bool traveller, string? accountGender = null,
        (short Month, short Year)? accountBirth = null)
    {
        var gender = accountGender ?? r.Gender;
        if (gender is null || !SocialGenders.All.Contains(gender)) return Invalid("gender");
        var (givenMonth, givenYear) = accountBirth is { } saved ? (saved.Month, saved.Year) : (r.BirthMonth, r.BirthYear);
        if (givenMonth is not { } month || givenYear is not { } year || !SocialRules.IsValidBirth(year, month)) return Invalid("birth");
        if (!SocialRules.IsAdult(year, month, todayIst)) return new ProfileBuild(null, SocialErrorTypes.Under18, null);
        var interests = SocialRules.CatalogList(r.Interests ?? [], SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax);
        if (interests is null) return Invalid("interests");
        var skills = SocialRules.CatalogList(r.Skills ?? [], SocialCatalog.Skills, SocialLimits.SkillsMin, SocialLimits.SkillsMax);
        if (skills is null) return Invalid("skills");
        var languages = traveller ? SocialRules.LanguageList(r.Languages) : [];
        if (languages is null) return new ProfileBuild(null, SocialErrorTypes.LanguagesRequired, new { field = "languages" });
        var about = CleanAbout(r.About);
        if (about.Error is { } aboutError) return aboutError;
        var city = CleanHome(r.HomeCityName, SocialLimits.HomeCityMax);
        var state = CleanHome(r.HomeStateName, SocialLimits.HomeStateMax);
        if (city.Check == HomeCheck.Bad) return Invalid("homeCity");
        if (state.Check == HomeCheck.Bad) return Invalid("homeState");
        if (city.Check == HomeCheck.NotAllowed) return NotAllowed("homeCity");
        if (state.Check == HomeCheck.NotAllowed) return NotAllowed("homeState");
        return new ProfileBuild(new UserProfile
        {
            UserId = userId, Gender = gender, BirthMonth = (short)month, BirthYear = (short)year, About = about.Text!,
            Interests = interests, Skills = skills, Languages = languages, HomeCityName = city.Value, HomeStateName = state.Value,
            IsPrivate = false, MessagePolicy = MessagePolicies.Everyone, NotifyMessages = true, NotifyFriends = true, NotifyPlanUpdates = true,
            NotifyProfileViews = true, ShowPlusBadge = true,
        }, null, null);
    }

    private static ProfileBuild Invalid(string field) => new(null, SocialErrorTypes.InvalidProfile, new { field });

    private static ProfileBuild NotAllowed(string field) => new(null, SocialErrorTypes.TextNotAllowed, new { field });

    internal static (string? Text, ProfileBuild? Error) CleanAbout(string? about)
    {
        var text = ContactMask.StripInvisible(about ?? string.Empty).Trim();
        if (text.Length == 0) return (string.Empty, null);
        if (text.Length < SocialLimits.AboutMin || text.Length > SocialLimits.AboutMax) return (null, Invalid("about"));
        var (masked, hit) = ContactMask.Apply(text);
        if (hit && ContactMask.IsOnlyMarks(masked)) return (null, NotAllowed("about"));
        if (masked.Length > SocialLimits.AboutMax) masked = masked[..SocialLimits.AboutMax];
        return (masked, null);
    }

    private enum HomeCheck { Ok, Bad, NotAllowed }

    // Home city / state (contract line 268): invisible characters stripped; too long = Bad (InvalidProfile); any contact
    // (phone digits, email, link, @handle) = NotAllowed (TextNotAllowed), never stored raw.
    private static (string? Value, HomeCheck Check) CleanHome(string? value, int max)
    {
        if (value is null) return (null, HomeCheck.Ok);
        var t = ContactMask.StripInvisible(value).Trim();
        if (t.Length == 0) return (null, HomeCheck.Ok);
        if (t.Length > max) return (null, HomeCheck.Bad);
        return SocialRules.PlaceHasContact(t) ? (null, HomeCheck.NotAllowed) : (t, HomeCheck.Ok);
    }

    // ------------------------------------------------------------------ /social/me

    // Statement 3 of GET /social/me (1 = IOutingLimitFacts.HeadAsync, 2 = CountsAsync). Every count is a bounded index scan.
    internal static readonly string MeCountsSql = $"""
        SELECT (SELECT count(*) FROM (SELECT 1 FROM {FriendSql.FriendRequests} r
                  JOIN "Users" s ON s."Id" = r."FromUserId" AND {ActiveSeeker("s")}
                  WHERE r."ToUserId" = @me AND r."Status" = '{FriendRequestStatuses.Pending}' AND r."ExpiresAt" > now()
                  LIMIT {FriendLimits.MaxPendingReceived}) x)::int AS "FriendRequests",
               (SELECT count(*) FROM (SELECT 1 FROM "TripJoinRequests" j
                  WHERE j."OwnerUserId" = @me AND j."Status" = '{JoinRequestStatuses.Waiting}'
                    AND NOT {BlockedEitherWay("@me", "j.\"RequesterId\"")}
                  LIMIT {MeCountCap}) x)::int AS "JoinRequests",
               (SELECT count(*) FROM (SELECT 1 FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
                  WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now()
                    AND {OutingSql.Writable("t")}
                  LIMIT {MeCountCap}) x)::int AS "Invites",
               COALESCE((SELECT sum(mm."UnreadCount") FROM "ChatRoomMembers" mm
                  WHERE mm."UserId" = @me AND mm."ListBucket" = '{ChatBuckets.People}' AND mm."UnreadCount" > 0 AND mm."LeftAt" IS NULL), 0)::int AS "ChatPeople",
               COALESCE((SELECT sum(mm."UnreadCount") FROM "ChatRoomMembers" mm
                  WHERE mm."UserId" = @me AND mm."ListBucket" = '{ChatBuckets.Requests}' AND mm."UnreadCount" > 0 AND mm."LeftAt" IS NULL), 0)::int AS "ChatRequests",
               COALESCE((SELECT sum(GREATEST(cr."LastSeq" - GREATEST(mm."LastReadSeq", cr."FirstLiveSeq" - 1), 0))
                  FROM "ChatRoomMembers" mm JOIN "ChatRooms" cr ON cr."Id" = mm."RoomId"
                  WHERE mm."UserId" = @me AND cr."Kind" = '{ChatKinds.Trip}' AND mm."LeftAt" IS NULL), 0)::int AS "ChatTrips",
               {OfficialChatService.UnreadOf("@me")} AS "ChatOfficial",
               COALESCE((SELECT sum(d."Count") FROM "ProfileViewDays" d
                  WHERE d."ViewedUserId" = @me AND d."Day" > @today - {OutingLimits.ProfileViewKeepDays}), 0)::int AS "ProfileViews",
               jc."JoinedPlans", jc."JoinedEvents", jc."JoinedRides"
        FROM (SELECT count(*) FILTER (WHERE x."Kind" = '{OutingKinds.Plan}')::int AS "JoinedPlans",
                     count(*) FILTER (WHERE x."Kind" = '{OutingKinds.Event}')::int AS "JoinedEvents",
                     count(*) FILTER (WHERE x."Kind" = '{OutingKinds.Ride}')::int AS "JoinedRides"
              FROM (SELECT t."Kind" FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
                    WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Joined}' AND t."State" = '{OutingStates.Active}'
                    LIMIT {MeCountCap}) x) jc
        """;

    public const int MeCountCap = 100;

    // Activity stamp: at most one write per user per IST day (the second call of the day finds the date equal and skips it).
    internal const string StampSql = """
        UPDATE "UserProfiles" SET "LastActiveDate" = @today WHERE "UserId" = @me AND "LastActiveDate" IS DISTINCT FROM @today
        """;

    public async Task<SocialMeDto> GetMeAsync(Guid me, CancellationToken ct = default)
    {
        var head = await facts.HeadAsync(me, ct);
        if (head is null) return new SocialMeDto { ServerNow = Now };
        var serverNow = head.ServerNow;
        var today = IstTime.TodayIst(serverNow);
        var limits = seekerLimits.ComputeFrom(head);
        var counts = await facts.CountsAsync(me, ct);
        // Pure pre-filter on the two statements already read (no SQL): the reconcile runs only on real drift.
        if (!head.OnHold && OutingLockRules.Drifted(counts, limits))
        {
            await locks.EnsureAsync(me, ct);
            counts = await facts.CountsAsync(me, ct);
        }
        var c = (await db.Database.SqlQueryRaw<MeCountsRow>(MeCountsSql, Uuid("me", me), Date("today", today)).ToListAsync(ct))[0];
        var profile = head.Profile;
        if (profile is not null && profile.LastActiveDate != today)
            await db.Database.ExecuteSqlRawAsync(StampSql, [Uuid("me", me), Date("today", today)], ct);

        var dto = new SocialMeDto
        {
            GuidelinesAccepted = profile is not null && SocialRules.GuidelinesAccepted(profile.GuidelinesAcceptedAt, profile.GuidelinesVersion),
            FaceStatus = head.FaceStatus, PhotoCount = head.PhotoCount,
            Limits = LimitsOf(limits, counts),
            Counts = new SocialMeCountsDto
            {
                Friends = profile?.FriendCount ?? 0, FriendRequests = c.FriendRequests, JoinRequests = c.JoinRequests, Invites = c.Invites,
                ChatUnread = new ChatUnreadDto
                {
                    People = c.ChatPeople, Trips = c.ChatTrips, Requests = c.ChatRequests, Official = c.ChatOfficial,
                    Total = c.ChatPeople + c.ChatTrips + c.ChatRequests + c.ChatOfficial,
                },
                ProfileViews = c.ProfileViews, JoinedPlans = c.JoinedPlans, JoinedEvents = c.JoinedEvents,
                JoinedRides = c.JoinedRides,
            },
            Plus = new PlusStateDto { IsPlus = limits.IsPlus, ShowBadge = profile?.ShowPlusBadge ?? true },
            ServerNow = serverNow,
        };
        if (profile is not null)
        {
            dto.Profile = MyProfileOf(head.UserId, head.Name, head.Username, head.PhotoUrl, head.CompletedTripsCount, profile, Now);
            if (profile.EventCityKey is { } key && (await cities.FindAsync(key)).City is { } city)
                dto.EventCity = new CityKeyNameDto { Key = city.CityKey, Name = city.Name };
            // Memoised per district: no statement once warm.
            dto.EventDistrict = (await ownDistrict.OfViewerAsync(profile.OwnDistrictId, ct)).District;
        }
        return dto;
    }

    public static SocialLimitsDto LimitsOf(SeekerLimits limits, OwnerCounts counts) => new()
    {
        Plans = new ItemLimitDto
        {
            Limit = limits.Plans, Used = counts.OpenPlans, Locked = counts.LockedPlans, FreeLimit = limits.FreePlans, PaidLimit = limits.PaidPlans,
        },
        Events = new ItemLimitDto
        {
            Limit = limits.Events, Used = counts.OpenEvents, Locked = counts.LockedEvents, FreeLimit = limits.FreeEvents, PaidLimit = limits.PaidEvents,
        },
        Rides = new ItemLimitDto
        {
            Limit = limits.Rides, Used = counts.OpenRides, Locked = counts.LockedRides, FreeLimit = limits.FreeRides, PaidLimit = limits.PaidRides,
        },
        JoinRequests = new LimitUseDto { Limit = limits.OpenJoinRequests, Used = counts.OpenJoinRequests },
        PlanState = limits.PlanState,
        GenderOnlyTrips = limits.GenderOnlyTrips,
        WomenOnlyOpen = counts.HasOpenWomenOnly,
        NearMe = limits.NearMe,
        TravelMode = limits.TravelMode,
        ProfileViews = limits.ProfileViews,
        GroupChat = limits.GroupChat,
        PeopleSearch = limits.PeopleSearch,
        CanUpgrade = limits.CanUpgrade,
    };

    public static MyProfileDto MyProfileOf(Guid userId, string? name, string? username, string? photoUrl, int completedTrips, UserProfile p, DateTime nowUtc) => new()
    {
        UserId = userId, Name = name ?? string.Empty, Username = username, PhotoUrl = Face(photoUrl), Initial = SocialRules.Initial(name),
        NameChangeAllowedAt = SocialRules.NameChangeAllowedAt(p.NameChangedAt, nowUtc),
        Gender = p.Gender, BirthMonth = p.BirthMonth, BirthYear = p.BirthYear,
        HomeCity = p.HomeCityName, HomeState = p.HomeStateName, About = p.About,
        Interests = p.Interests.ToList(), Skills = p.Skills.ToList(), Languages = p.Languages.ToList(),
        IsPrivate = p.IsPrivate, MessagePolicy = p.MessagePolicy,
        NotifyMessages = p.NotifyMessages, NotifyFriends = p.NotifyFriends, NotifyPlanUpdates = p.NotifyPlanUpdates,
        NotifyNearbyTrips = p.NotifyNearbyTrips, NotifyProfileViews = p.NotifyProfileViews,
        CompletedTrips = Math.Max(0, completedTrips), Level = TravelLevels.Level(completedTrips),
    };

    private const string MyProfileSql = """
        SELECT u."Id" AS "UserId", u."Name", u."Username", u."ProfilePhotoUrl" AS "PhotoUrl", u."CompletedTripsCount" AS "CompletedTrips"
        FROM "Users" u WHERE u."Id" = @me
        """;

    public async Task<MyProfileDto?> MyProfileAsync(Guid me, CancellationToken ct = default)
    {
        var profile = await db.Set<UserProfile>().AsNoTracking().FirstOrDefaultAsync(x => x.UserId == me, ct);
        if (profile is null) return null;
        var u = (await db.Database.SqlQueryRaw<UserRow>(MyProfileSql, Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        return u is null ? null : MyProfileOf(u.UserId, u.Name, u.Username, u.PhotoUrl, u.CompletedTrips, profile, Now);
    }

    // ------------------------------------------------------------------ writes

    // PUT /social/me/onboarding (existing accounts, any role). Insert once; a second call is IdentityLocked. A phone that deleted
    // its account comes back with the same identity, its hold, its blockers and its bans (IReturningAccount), in one transaction.
    internal const string OnboardSql = """
        INSERT INTO "UserProfiles" ("UserId", "Gender", "BirthMonth", "BirthYear", "About", "Interests", "Skills", "Languages",
                                    "HomeCityName", "HomeStateName", "IsPrivate", "MessagePolicy", "NotifyMessages", "CompletedAt", "UpdatedAt")
        SELECT @me, @gender, @bm, @by, @about, @interests, @skills, @languages, @city, @state, FALSE, 'Everyone', TRUE, now(), now()
        WHERE EXISTS (SELECT 1 FROM "Users" u WHERE u."Id" = @me)
        ON CONFLICT ("UserId") DO NOTHING
        """;

    // An account that changed its phone to a returning number never ran ReturningAccount for it: as at account creation the
    // record's identity wins over the account's, else the profile would be refused (IdentityLocked) with nothing to correct.
    internal static readonly string OnboardFactsSql = $"""
        SELECT (u."RoleId" = '{UserRoles.SeekerId}'::uuid) AS "IsSeeker",
               CASE WHEN u."Gender" IS NULL THEN NULL ELSE COALESCE(r."Gender", u."Gender") END AS "Gender",
               CASE WHEN u."BirthMonth" IS NULL THEN NULL ELSE COALESCE(r."BirthMonth", u."BirthMonth") END AS "BirthMonth",
               CASE WHEN u."BirthYear" IS NULL THEN NULL ELSE COALESCE(r."BirthYear", u."BirthYear") END AS "BirthYear",
               (SELECT count(*)::int FROM "UserPhotos" ph WHERE ph."UserId" = u."Id") AS "Photos"
        FROM "Users" u
        LEFT JOIN LATERAL (SELECT d."Gender", d."BirthMonth", d."BirthYear" FROM "DeletedAccountRecords" d
                           WHERE d."PhoneNumber" = u."PhoneNumber" ORDER BY d."DeletedAt" DESC LIMIT 1) r ON true
        WHERE u."Id" = @me
        """;

    private const string AccountIdentitySql = """
        UPDATE "Users" SET "Gender" = COALESCE("Gender", @gender), "BirthMonth" = COALESCE("BirthMonth", @bm),
               "BirthYear" = COALESCE("BirthYear", @by), "UpdatedAt" = now()
        WHERE "Id" = @me AND ("Gender" IS NULL OR "BirthMonth" IS NULL)
        """;

    private const string PhoneSql = """SELECT u."PhoneNumber" AS "Value" FROM "Users" u WHERE u."Id" = @me""";

    public async Task<BuddyResult<MyProfileDto>> OnboardAsync(Guid me, SocialOnboardingRequest request, CancellationToken ct = default)
    {
        var facts = (await db.Database.SqlQueryRaw<OnboardFactsRow>(OnboardFactsSql, Uuid("me", me)).ToListAsync(ct)).FirstOrDefault();
        var traveller = facts?.IsSeeker ?? false;
        var built = Build(me, request, IstTime.TodayIst(Now), traveller, facts?.Gender,
            facts is { BirthMonth: { } bm, BirthYear: { } by } ? (bm, by) : null);
        if (built.Profile is null) return BuddyResult<MyProfileDto>.Fail(built.ErrorType!, built.ErrorData);
        if (traveller && facts!.Photos < SocialLimits.PhotosMin) return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.PhotosRequired);
        var p = built.Profile;
        var outcome = await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            if (traveller)
            {
                // The Users row lock is the one every photo change takes: the count below cannot change before the commit.
                await db.Database.SqlQueryRaw<string>(UserPhotosService.LockUserSql, Uuid("user", me)).ToListAsync(c);
                var photos = (await db.Database.SqlQueryRaw<int>(UserPhotosService.CountSql, Uuid("user", me)).ToListAsync(c)).FirstOrDefault();
                if (photos < SocialLimits.PhotosMin) return SocialErrorTypes.PhotosRequired;
            }
            var inserted = await db.Database.ExecuteSqlRawAsync(OnboardSql,
            [
                Uuid("me", me), Text("gender", p.Gender), new NpgsqlParameter("bm", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = p.BirthMonth },
                new NpgsqlParameter("by", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = p.BirthYear }, Text("about", p.About),
                Texts("interests", p.Interests), Texts("skills", p.Skills), Texts("languages", p.Languages),
                NullText("city", p.HomeCityName), NullText("state", p.HomeStateName),
            ], c);
            if (inserted == 0) return SocialErrorTypes.IdentityLocked;
            // An account without gender or birth takes what its profile was made with (rolled back with the rest on a refusal).
            await db.Database.ExecuteSqlRawAsync(AccountIdentitySql,
            [
                Uuid("me", me), Text("gender", p.Gender), new NpgsqlParameter("bm", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = p.BirthMonth },
                new NpgsqlParameter("by", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = p.BirthYear },
            ], c);
            var phone = (await db.Database.SqlQueryRaw<string>(PhoneSql, Uuid("me", me)).ToListAsync(c)).FirstOrDefault();
            if (!string.IsNullOrEmpty(phone) && await returning.ApplyAsync(me, phone, c) is { Ok: false } refused)
            {
                await tx.RollbackAsync(c);
                return refused.ErrorType;
            }
            await tx.CommitAsync(c);
            return (string?)null;
        }, ct, logger), SocialErrorTypes.TooManyRequests);
        if (outcome is not null) return BuddyResult<MyProfileDto>.Fail(outcome);
        return BuddyResult<MyProfileDto>.Success((await MyProfileAsync(me, ct))!);
    }

    public async Task<BuddyResult<MyProfileDto>> UpdateProfileAsync(Guid me, UpdateSocialProfileRequest r, CancellationToken ct = default)
    {
        if (r.Gender != null || r.BirthMonth != null || r.BirthYear != null) return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.IdentityLocked);
        var profile = await db.Set<UserProfile>().FirstOrDefaultAsync(x => x.UserId == me, ct);
        if (profile is null) return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.ProfileRequired);

        // Every field is checked before anything is written; the name and the profile are then saved together (one SaveChanges).
        string? name = null;
        if (r.Name != null)
        {
            name = ContactMask.StripInvisible(r.Name).Trim();
            if (name.Length == 0 || name.Length > SocialLimits.NameMax) return Fail("name");
            if (ContactMask.HasDigitRun(name) || ContactMask.Apply(name).Masked) return NotAllowed("name");
        }
        if (r.About != null)
        {
            var about = CleanAbout(r.About);
            if (about.Error is { } e) return BuddyResult<MyProfileDto>.Fail(e.ErrorType!, e.ErrorData);
            profile.About = about.Text!;
        }
        if (r.Interests != null)
        {
            var v = SocialRules.CatalogList(r.Interests, SocialCatalog.Interests, SocialLimits.InterestsMin, SocialLimits.InterestsMax);
            if (v is null) return Fail("interests");
            profile.Interests = v;
        }
        if (r.Skills != null)
        {
            var v = SocialRules.CatalogList(r.Skills, SocialCatalog.Skills, SocialLimits.SkillsMin, SocialLimits.SkillsMax);
            if (v is null) return Fail("skills");
            profile.Skills = v;
        }
        var seeker = await db.Users.AsNoTracking().AnyAsync(u => u.Id == me && u.RoleId == UserRoles.SeekerId, ct);
        if (seeker && r.Languages != null)
        {
            var v = SocialRules.LanguageList(r.Languages);
            if (v is null) return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.LanguagesRequired, new { field = "languages" });
            profile.Languages = v;
        }
        if (r.HomeCityName != null)
        {
            var c = CleanHome(r.HomeCityName, SocialLimits.HomeCityMax);
            if (c.Check == HomeCheck.Bad) return Fail("homeCity");
            if (c.Check == HomeCheck.NotAllowed) return NotAllowed("homeCity");
            profile.HomeCityName = c.Value;
        }
        if (r.HomeStateName != null)
        {
            var c = CleanHome(r.HomeStateName, SocialLimits.HomeStateMax);
            if (c.Check == HomeCheck.Bad) return Fail("homeState");
            if (c.Check == HomeCheck.NotAllowed) return NotAllowed("homeState");
            profile.HomeStateName = c.Value;
        }
        var now = Now;
        var user = name != null ? await db.Users.FirstAsync(u => u.Id == me, ct) : null;
        // Spec 23.9: only a different name counts; the stamp and the save commit together (a refused change writes nothing).
        var renamed = user != null && SocialRules.IsNameChange(user.Name, name!);
        profile.UpdatedAt = now;
        if (renamed)
        {
            // The retry keeps the tracker: the edited rows are saved again by the second attempt.
            var refused = await LockTimeout.RunAsync(() => PgRetry.OnceAsync<BuddyResult<MyProfileDto>?>(async c =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                await LockTimeout.SetAsync(db, c);
                var stamp = await NameChangeStamp.TryAsync(db, me, now, c);
                if (stamp.Outcome == NameStamp.TooSoon)
                    return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.NameChangeTooSoon, new
                    {
                        nextAllowedAt = stamp.NextAllowedAt,
                        retryAfterSeconds = stamp.NextAllowedAt is { } next ? RateLimitRetry.Seconds(next, now) : (int?)null,
                    });
                user!.Name = name;
                user.UpdatedAt = now;
                await db.SaveChangesAsync(c);
                await tx.CommitAsync(c);
                return null;
            }, ct, logger), BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.TooManyRequests));
            if (refused is not null)
            {
                db.ChangeTracker.Clear();
                return refused;
            }
        }
        else await db.SaveChangesAsync(ct);
        return BuddyResult<MyProfileDto>.Success((await MyProfileAsync(me, ct))!);

        static BuddyResult<MyProfileDto> Fail(string field) => BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.InvalidProfile, new { field });
        static BuddyResult<MyProfileDto> NotAllowed(string field) => BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.TextNotAllowed, new { field });
    }

    // Spec 25: stores the acceptance of the current guidelines version; idempotent (a second call keeps the first time).
    private static readonly string AcceptGuidelinesSql = $"""
        UPDATE "UserProfiles" SET "GuidelinesAcceptedAt" = CASE WHEN "GuidelinesVersion" >= {SocialLimits.GuidelinesVersion} AND "GuidelinesAcceptedAt" IS NOT NULL THEN "GuidelinesAcceptedAt" ELSE now() END,
               "GuidelinesVersion" = GREATEST("GuidelinesVersion", {SocialLimits.GuidelinesVersion})
        WHERE "UserId" = @me
        RETURNING "UserId" AS "Value"
        """;

    public async Task<BuddyResult<bool>> AcceptGuidelinesAsync(Guid me, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<Guid>(AcceptGuidelinesSql, Uuid("me", me)).ToListAsync(ct);
        return rows.Count == 0 ? BuddyResult<bool>.Fail(SocialErrorTypes.ProfileRequired) : BuddyResult<bool>.Success(true);
    }

    // PUT /social/me/area (owner 2026-11-27): the district only, never coordinates. Written when the district changed or the
    // stored one is 6 hours old (AreaRefreshAfter), so app start / resume calls cost one indexed read. Unknown district = 400.
    internal static readonly string AreaSql = $"""
        WITH d AS (SELECT x."Id" FROM "Districts" x WHERE x."Id" = @district),
        u AS (
          UPDATE "UserProfiles" p SET "LastDistrictId" = @district, "LastDistrictAt" = now()
          WHERE p."UserId" = @me AND EXISTS (SELECT 1 FROM d)
            AND (p."LastDistrictId" IS DISTINCT FROM @district OR p."LastDistrictAt" IS NULL
                 OR p."LastDistrictAt" < now() - {Interval(PostNotifyRules.AreaRefreshAfter)})
          RETURNING p."LastDistrictAt")
        SELECT EXISTS (SELECT 1 FROM d) AS "Known",
               EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me) AS "HasProfile",
               (EXISTS (SELECT 1 FROM u) AND EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me
                  AND (p."LastDistrictId" IS DISTINCT FROM @district OR p."LastDistrictAt" IS NULL
                       OR p."LastDistrictAt" <= now() - {Interval(PostNotifyRules.AreaStaleAfter)}))) AS "Moved",
               COALESCE((SELECT u."LastDistrictAt" FROM u),
                        (SELECT p."LastDistrictAt" FROM "UserProfiles" p WHERE p."UserId" = @me)) AS "At"
        """;

    public async Task<BuddyResult<AreaDto>> SetAreaAsync(Guid me, Guid districtId, CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQueryRaw<AreaRow>(AreaSql, Uuid("me", me), Uuid("district", districtId)).ToListAsync(ct)).First();
        if (!row.HasProfile) return BuddyResult<AreaDto>.Fail(SocialErrorTypes.ProfileRequired);
        if (!row.Known) return BuddyResult<AreaDto>.Fail(SocialErrorTypes.InvalidArea, new { field = "districtId" });
        return BuddyResult<AreaDto>.Success(new AreaDto { DistrictId = districtId, UpdatedAt = Utc(row.At ?? Now) });
    }

    private sealed class AreaRow
    {
        public bool Known { get; set; }
        public bool HasProfile { get; set; }
        public bool Moved { get; set; }
        public DateTime? At { get; set; }
    }

    public async Task<BuddyResult<MyProfileDto>> UpdatePrivacyAsync(Guid me, UpdatePrivacyRequest r, CancellationToken ct = default)
    {
        if (r.MessagePolicy != null && !MessagePolicies.All.Contains(r.MessagePolicy))
            return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.InvalidProfile, new { field = "messagePolicy" });
        var profile = await db.Set<UserProfile>().FirstOrDefaultAsync(x => x.UserId == me, ct);
        if (profile is null) return BuddyResult<MyProfileDto>.Fail(SocialErrorTypes.ProfileRequired);
        if (r.IsPrivate is { } isPrivate) profile.IsPrivate = isPrivate;
        if (r.MessagePolicy != null) profile.MessagePolicy = r.MessagePolicy;
        if (r.NotifyMessages is { } nm) profile.NotifyMessages = nm;
        if (r.NotifyFriends is { } nf) profile.NotifyFriends = nf;
        if (r.NotifyPlanUpdates is { } np) profile.NotifyPlanUpdates = np;
        if (r.NotifyNearbyTrips is { } nn) profile.NotifyNearbyTrips = nn;
        if (r.NotifyProfileViews is { } nv) profile.NotifyProfileViews = nv;
        profile.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return BuddyResult<MyProfileDto>.Success((await MyProfileAsync(me, ct))!);
    }

    // PUT /social/me/plus-badge {show}: the user's own switch; the badge shows only while he is also entitled.
    private const string PlusBadgeSql = """
        UPDATE "UserProfiles" SET "ShowPlusBadge" = @show, "UpdatedAt" = now() WHERE "UserId" = @me
        """;

    public async Task<BuddyResult<PlusStateDto>> SetPlusBadgeAsync(Guid me, bool show, CancellationToken ct = default)
    {
        if (await db.Database.ExecuteSqlRawAsync(PlusBadgeSql, [Uuid("me", me), Bool("show", show)], ct) == 0)
            return BuddyResult<PlusStateDto>.Fail(SocialErrorTypes.ProfileRequired);
        var limits = await seekerLimits.GetAsync(me, ct);
        return BuddyResult<PlusStateDto>.Success(new PlusStateDto { IsPlus = limits.IsPlus, ShowBadge = show });
    }

    // PUT /social/me/event-city: the device point resolves to a district and a city ONCE (never stored, never logged); only
    // the district id and the city key are kept. One conditional UPDATE each (the SetAreaAsync shape): the same value is a
    // no-op; a different one is stored only when none is stored or the stored one is 6 hours old (EventCityChangeHours).
    // A point outside every active district clears the own district under the same rule; a stored district that is no
    // longer active is replaced at once. Answers what is stored after the call.
    internal static readonly string OwnDistrictSql = $"""
        WITH u AS (
          UPDATE "UserProfiles" p SET "OwnDistrictId" = @district, "OwnDistrictSetAt" = now()
          WHERE p."UserId" = @me AND p."OwnDistrictId" IS DISTINCT FROM @district
            AND (p."OwnDistrictId" IS NULL OR p."OwnDistrictSetAt" IS NULL
                 OR p."OwnDistrictSetAt" <= now() - interval '{OutingLimits.EventCityChangeHours} hours'
                 OR NOT EXISTS (SELECT 1 FROM "Districts" d WHERE d."Id" = p."OwnDistrictId" AND d."IsActive"))
          RETURNING p."UserId")
        SELECT EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me) AS "HasProfile",
               CASE WHEN EXISTS (SELECT 1 FROM u) THEN @district
                    ELSE (SELECT p."OwnDistrictId" FROM "UserProfiles" p WHERE p."UserId" = @me) END AS "DistrictId"
        """;

    internal static readonly string EventCitySql = $"""
        WITH u AS (
          UPDATE "UserProfiles" p SET "EventCityKey" = @key, "EventCitySetAt" = now()
          WHERE p."UserId" = @me AND p."EventCityKey" IS DISTINCT FROM @key
            AND (p."EventCityKey" IS NULL OR p."EventCitySetAt" IS NULL OR p."EventCitySetAt" <= now() - interval '{OutingLimits.EventCityChangeHours} hours')
          RETURNING p."EventCityKey", p."EventCitySetAt")
        SELECT EXISTS (SELECT 1 FROM "UserProfiles" p WHERE p."UserId" = @me) AS "HasProfile",
               COALESCE((SELECT u."EventCityKey" FROM u), (SELECT p."EventCityKey" FROM "UserProfiles" p WHERE p."UserId" = @me)) AS "Key",
               COALESCE((SELECT u."EventCitySetAt" FROM u), (SELECT p."EventCitySetAt" FROM "UserProfiles" p WHERE p."UserId" = @me)) AS "SetAt"
        """;

    public async Task<BuddyResult<EventCityDto>> SetEventCityAsync(Guid me, double latitude, double longitude, CancellationToken ct = default)
    {
        var here = await ownDistrict.OfPointAsync(latitude, longitude, ct);
        var own = (await db.Database.SqlQueryRaw<OwnDistrictRow>(OwnDistrictSql, Uuid("me", me), NullUuid("district", here?.Id)).ToListAsync(ct)).First();
        if (!own.HasProfile) return BuddyResult<EventCityDto>.Fail(SocialErrorTypes.ProfileRequired);
        var district = own.DistrictId is not { } kept ? null : kept == here?.Id ? here : await ownDistrict.FindActiveAsync(kept, ct);

        var pin = await cities.ResolveAsync(latitude, longitude);
        if (!pin.Available) return BuddyResult<EventCityDto>.Fail(SocialErrorTypes.CityCatalogUnavailable);
        if (pin.City is not { } resolved)
        {
            return BuddyResult<EventCityDto>.Success(new EventCityDto
            {
                Available = true, WithinGuard = false, EventCity = await StoredCityAsync(me, ct), District = district, InDistrict = here is not null,
            });
        }
        var row = (await db.Database.SqlQueryRaw<EventCityRow>(EventCitySql, Uuid("me", me), Long("key", resolved.CityKey)).ToListAsync(ct)).First();
        if (!row.HasProfile) return BuddyResult<EventCityDto>.Fail(SocialErrorTypes.ProfileRequired);
        var dto = new EventCityDto { Available = true, WithinGuard = true, District = district, InDistrict = here is not null };
        if (row.Key is { } key)
        {
            dto.EventCity = key == resolved.CityKey
                ? new CityKeyNameDto { Key = key, Name = resolved.Name }
                : (await cities.FindAsync(key)).City is { } stored ? new CityKeyNameDto { Key = stored.CityKey, Name = stored.Name } : null;
            if (key != resolved.CityKey && row.SetAt is { } setAt)
                dto.ChangeAvailableAt = Utc(setAt) + OutingLimits.EventCityChangeAfter;
        }
        return BuddyResult<EventCityDto>.Success(dto);
    }

    private async Task<CityKeyNameDto?> StoredCityAsync(Guid me, CancellationToken ct)
    {
        var key = await db.Set<UserProfile>().AsNoTracking().Where(p => p.UserId == me).Select(p => p.EventCityKey).FirstOrDefaultAsync(ct);
        return key is { } k && (await cities.FindAsync(k)).City is { } c ? new CityKeyNameDto { Key = c.CityKey, Name = c.Name } : null;
    }

    // ------------------------------------------------------------------ other person

    internal static readonly string TravellerSql = $"""
        SELECT u."Id" AS "UserId", COALESCE(u."Name", '') AS "Name", u."Username", u."ProfilePhotoUrl" AS "PhotoUrl",
               p."BirthYear", p."BirthMonth", p."HomeCityName" AS "HomeCity", p."About", p."Interests", p."Skills", p."Languages", p."IsPrivate",
               (u."FaceStatus" = '{FaceStatuses.Verified}') AS "Verified",
               ARRAY(SELECT ph."PhotoUrl" FROM "UserPhotos" ph WHERE ph."UserId" = u."Id" ORDER BY ph."Position") AS "Photos",
               {FriendDb.PlusSql("u", "p")} AS "Plus"
        FROM "Users" u JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE u."Id" = @him AND {ActiveSeeker("u")} AND NOT {BlockedEitherWay("@me", "@him")}
        """;

    // Photos 2 and 3 are visible to everyone who opens the profile (spec 2.0 Who sees photos); only the text fields are locked.
    internal static List<ProfilePhotoDto> VisiblePhotos(IReadOnlyList<string> urls)
        => urls.Select((u, i) => new ProfilePhotoDto { Position = i + 1, Url = u }).ToList();

    // null = 404 PersonNotFound (unknown, not a seeker, paused, no profile, blocked either way). A view is recorded (Redis only)
    // for anyone but the caller himself; the block check above already ran.
    public async Task<TravellerProfileDto?> TravellerAsync(Guid me, Guid him, CancellationToken ct = default)
    {
        var r = (await db.Database.SqlQueryRaw<TravellerRow>(TravellerSql, Uuid("me", me), Uuid("him", him), await plusPlans.ParameterAsync())
            .ToListAsync(ct)).FirstOrDefault();
        if (r is null) return null;
        var self = me == him;
        var friend = self
            ? new FriendStateDto { State = FriendStates.Self }
            : (await relations.ForManyAsync(me, [him], ct))[him];
        var areFriends = friend.State == FriendStates.Friends;
        var locked = r.IsPrivate && !areFriends && !self;
        if (!self) views.Record(me, him);
        return new TravellerProfileDto
        {
            UserId = r.UserId, Name = r.Name, PhotoUrl = Face(r.PhotoUrl), Initial = SocialRules.Initial(r.Name),
            Age = OutingClock.Age(r.BirthYear, r.BirthMonth, IstTime.TodayIst(Now)),
            Plus = r.Plus, Friend = friend, PrivateProfile = locked, Verified = r.Verified,
            Photos = VisiblePhotos(r.Photos),
            Username = areFriends || self ? r.Username : null,
            HomeCity = locked ? null : r.HomeCity,
            About = locked ? null : r.About,
            Interests = locked ? null : r.Interests.ToList(),
            Skills = locked ? null : r.Skills.ToList(),
            Languages = locked ? null : r.Languages.ToList(),
        };
    }

    // PUT /admin/users/{id}/identity: the only path that changes gender / birth, audited in the same transaction; it also clears
    // the WrongGender review (GenderReviewAt). It may also
    // change the name (spec 23.9: any time, and it never sets NameChangedAt, so the user is not locked by it).
    // ProfileRequired = no social profile (404); Under18 = the corrected birth month is under 18 or in the future (400).
    // audit = the caller's AdminAuditLog step; it runs on this context inside the transaction, so the change and its audit row
    // commit together.
    public async Task<BuddyResult<AdminIdentityDto>> AdminSetIdentityAsync(
        Guid adminId, Guid userId, AdminIdentityRequest r, Func<CancellationToken, Task>? audit = null, CancellationToken ct = default)
    {
        return await PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var p = (await db.Set<UserProfile>().FromSqlRaw("""SELECT * FROM "UserProfiles" WHERE "UserId" = @u FOR UPDATE""", Uuid("u", userId))
                .ToListAsync(c)).FirstOrDefault();
            if (p is null) return BuddyResult<AdminIdentityDto>.Fail(SocialErrorTypes.ProfileRequired);
            var year = r.BirthYear ?? p.BirthYear;
            var month = r.BirthMonth ?? p.BirthMonth;
            if (!SocialRules.IsAdult(year, month, IstTime.TodayIst(Now))) return BuddyResult<AdminIdentityDto>.Fail(SocialErrorTypes.Under18);
            var user = await db.Users.FirstAsync(u => u.Id == userId, c);
            var newName = r.Name is null ? null : ContactMask.StripInvisible(r.Name).Trim();
            if (newName is { Length: 0 } || newName?.Length > SocialLimits.NameMax)
                return BuddyResult<AdminIdentityDto>.Fail(SocialErrorTypes.InvalidProfile, new { field = "name" });
            var oldName = user.Name;
            db.Set<ProfileIdentityAudit>().Add(new ProfileIdentityAudit
            {
                UserId = userId, OldGender = p.Gender, OldBirthMonth = p.BirthMonth, OldBirthYear = p.BirthYear,
                NewGender = r.Gender ?? p.Gender, NewBirthMonth = (short)month, NewBirthYear = (short)year,
                OldName = newName != null ? oldName : null, NewName = newName,
                AdminId = adminId, Reason = r.Reason.Trim(), CreatedAt = Now,
            });
            if (newName != null)
            {
                user.Name = newName;
                user.UpdatedAt = Now;
            }
            if (r.Gender != null) p.Gender = r.Gender;
            p.BirthMonth = (short)month;
            p.BirthYear = (short)year;
            // The account carries the same identity as the profile.
            user.Gender = p.Gender;
            user.BirthMonth = p.BirthMonth;
            user.BirthYear = p.BirthYear;
            user.UpdatedAt = Now;
            p.GenderReviewAt = null;
            p.UpdatedAt = Now;
            // Spec 22: the poster's own gender no longer limits his posts' join rule, so a correction leaves his posts as they are.
            await db.SaveChangesAsync(c);
            if (audit is not null) await audit(c);
            await tx.CommitAsync(c);
            logger.LogInformation("admin.action {Action} {AdminId} {TargetId}", "social.identity", adminId, userId);
            return BuddyResult<AdminIdentityDto>.Success(new AdminIdentityDto
            {
                Name = user.Name ?? string.Empty, Gender = p.Gender, BirthMonth = p.BirthMonth, BirthYear = p.BirthYear,
            });
        }, ct, logger);
    }

    private sealed class MeCountsRow
    {
        public int FriendRequests { get; set; }
        public int JoinRequests { get; set; }
        public int Invites { get; set; }
        public int ChatPeople { get; set; }
        public int ChatRequests { get; set; }
        public int ChatTrips { get; set; }
        public int ChatOfficial { get; set; }
        public int ProfileViews { get; set; }
        public int JoinedPlans { get; set; }
        public int JoinedEvents { get; set; }
        public int JoinedRides { get; set; }
    }

    private sealed class UserRow
    {
        public Guid UserId { get; set; }
        public string? Name { get; set; }
        public string? Username { get; set; }
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
    }

    private sealed class OwnDistrictRow
    {
        public bool HasProfile { get; set; }
        public Guid? DistrictId { get; set; }
    }

    private sealed class EventCityRow
    {
        public bool HasProfile { get; set; }
        public long? Key { get; set; }
        public DateTime? SetAt { get; set; }
    }

    private sealed class TravellerRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Username { get; set; }
        public string? PhotoUrl { get; set; }
        public short BirthYear { get; set; }
        public short BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public string About { get; set; } = string.Empty;
        public string[] Interests { get; set; } = [];
        public string[] Skills { get; set; } = [];
        public string[] Languages { get; set; } = [];
        public bool IsPrivate { get; set; }
        public bool Verified { get; set; }
        public string[] Photos { get; set; } = [];
        public bool Plus { get; set; }
    }

    private sealed class OnboardFactsRow
    {
        public bool IsSeeker { get; set; }
        public string? Gender { get; set; }
        public short? BirthMonth { get; set; }
        public short? BirthYear { get; set; }
        public int Photos { get; set; }
    }
}
