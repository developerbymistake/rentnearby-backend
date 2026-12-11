using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// Contract 2.2: onboarding once, identity locked, under 18 stores nothing, admin identity correction audited.
// Needs RENTNEARBY_TEST_DB; skipped without it.
public class ProfileIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialProfileService Profiles(ApplicationDbContext ctx, TimeProvider? clock = null)
        => new RentNearBy.Tests.Friends.ProfileKit(ctx, clock: clock).Service;

    // Spec 23.9 tests move the clock across the 14 days; whole seconds so the timestamptz round trip compares exactly.
    private sealed class MovableClock : TimeProvider
    {
        public DateTime Utc { get; set; } = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(6), DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() => new(Utc);
    }

    private static DateTime? NextAllowed(object? data) => (DateTime?)data?.GetType().GetProperty("nextAllowedAt")?.GetValue(data);

    private static SocialOnboardingRequest Onboarding(int birthYear = 1995) => new()
    {
        Gender = SocialGenders.Female, BirthMonth = 5, BirthYear = birthYear, Interests = ["Mountains", "Treks", "Food"],
        Skills = ["Photographer", "Driver"], Languages = ["Hindi", "English"], About = "Hills over beaches. Chai at every stop.",
    };

    // Onboarding needs 2 stored profile photos for a traveller (PhotosRequired).
    internal static async Task AddPhotosAsync(ApplicationDbContext ctx, Guid user, short count = 2)
    {
        for (short i = 1; i <= count; i++)
            ctx.UserPhotos.Add(new RentNearBy.Core.Entities.UserPhoto
            {
                Id = Guid.NewGuid(), UserId = user, Position = i, PhotoUrl = $"https://res.cloudinary.com/x/image/upload/p{i}.jpg",
                FilePath = $"bakhli/user_{user}/profile/{i}", CreatedAt = DateTime.UtcNow,
            });
        await ctx.SaveChangesAsync();
    }

    private async Task<Guid> AccountAsync()
    {
        await using var ctx = CreateContext();
        var me = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await AddPhotosAsync(ctx, me);
        return me;
    }

    [IntegrationFact]
    public async Task Onboarding_runs_once_and_a_second_call_is_identity_locked()
    {
        var me = await AccountAsync();
        await using (var ctx = CreateContext())
        {
            var first = await Profiles(ctx).OnboardAsync(me, Onboarding());
            Assert.True(first.Ok, first.ErrorType);
            Assert.Equal(SocialGenders.Female, first.Value!.Gender);
            var again = await Profiles(ctx).OnboardAsync(me, Onboarding(1990));
            Assert.Equal(SocialErrorTypes.IdentityLocked, again.ErrorType);
        }
        await using var check = CreateContext();
        var row = await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me);
        Assert.Equal((SocialGenders.Female, (short)5, (short)1995), (row.Gender, row.BirthMonth, row.BirthYear));
    }

    // A phone change to a number with a deletion record: ReturningAccount never ran for it, so onboarding takes its identity.
    [IntegrationFact]
    public async Task An_account_that_moved_to_a_returning_phone_gets_the_records_identity_and_is_not_stuck()
    {
        var me = await AccountAsync();
        await using (var seed = CreateContext())
        {
            await seed.Users.Where(u => u.Id == me).ExecuteUpdateAsync(s => s.SetProperty(u => u.Gender, SocialGenders.Male)
                .SetProperty(u => u.BirthMonth, (short?)1).SetProperty(u => u.BirthYear, (short?)1990));
            var phone = await seed.Users.Where(u => u.Id == me).Select(u => u.PhoneNumber).SingleAsync();
            seed.Set<RentNearBy.Core.Entities.DeletedAccountRecord>().Add(new()
            {
                Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
                DeletedAt = DateTime.UtcNow.AddDays(-2), Gender = SocialGenders.Female, BirthMonth = 5, BirthYear = 1995,
            });
            await seed.SaveChangesAsync();
        }
        await using (var ctx = CreateContext())
        {
            var done = await Profiles(ctx).OnboardAsync(me, Onboarding());
            Assert.True(done.Ok, done.ErrorType);
        }
        await using var check = CreateContext();
        var row = await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me);
        Assert.Equal((SocialGenders.Female, (short)5, (short)1995), (row.Gender, row.BirthMonth, row.BirthYear));
        Assert.Equal(SocialGenders.Female, await check.Users.Where(u => u.Id == me).Select(u => u.Gender).SingleAsync());
    }

    [IntegrationFact]
    public async Task A_traveller_with_fewer_than_two_photos_is_refused_PhotosRequired_and_stores_nothing()
    {
        Guid me;
        await using (var ctx = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(ctx, 1))[0];
            await AddPhotosAsync(ctx, me, 1);
            Assert.Equal(SocialErrorTypes.PhotosRequired, (await Profiles(ctx).OnboardAsync(me, Onboarding())).ErrorType);
        }
        await using var check = CreateContext();
        Assert.False(await check.Set<UserProfile>().AnyAsync(p => p.UserId == me));
    }

    [IntegrationFact]
    public async Task A_traveller_and_an_owner_may_leave_languages_out_and_an_owner_needs_no_photos()
    {
        var traveller = await AccountAsync();
        var owner = await AccountAsync();
        await using (var ctx = CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync("""DELETE FROM "UserPhotos" WHERE "UserId" = {0}""", owner);
            await ctx.Database.ExecuteSqlRawAsync("""UPDATE "Users" SET "RoleId" = {1} WHERE "Id" = {0}""", owner, RentNearBy.Core.Models.UserRoles.StayOwnerId);
            var noLanguage = Onboarding();
            noLanguage.Languages = null;
            var travelled = await Profiles(ctx).OnboardAsync(traveller, noLanguage);
            Assert.True(travelled.Ok, travelled.ErrorType);
            Assert.Empty(travelled.Value!.Languages);
            var done = await Profiles(ctx).OnboardAsync(owner, noLanguage);
            Assert.True(done.Ok, done.ErrorType);
            Assert.Empty(done.Value!.Languages);
        }
        await using var check = CreateContext();
        Assert.True(await check.Set<UserProfile>().AnyAsync(p => p.UserId == traveller));
    }

    [IntegrationFact]
    public async Task Profile_edit_keeps_languages_when_left_out_and_an_empty_list_clears_them()
    {
        var me = await AccountAsync();
        await using var ctx = CreateContext();
        Assert.Equal(["Hindi", "English"], (await Profiles(ctx).OnboardAsync(me, Onboarding())).Value!.Languages);
        var kept = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { About = "Hills over beaches. Chai at every stop!" });
        Assert.Equal(["Hindi", "English"], kept.Value!.Languages);
        var emptied = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { About = "" });
        Assert.True(emptied.Ok, emptied.ErrorType);
        Assert.Equal(string.Empty, emptied.Value!.About);
        Assert.Empty((await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Languages = [] })).Value!.Languages);
        Assert.Equal(SocialErrorTypes.LanguagesRequired, (await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Languages = ["Klingon"] })).ErrorType);
        var changed = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Languages = ["Tamil"] });
        Assert.Equal(["Tamil"], changed.Value!.Languages);
    }

    [IntegrationFact]
    public async Task Under_18_stores_nothing()
    {
        var me = await AccountAsync();
        await using (var ctx = CreateContext())
        {
            var result = await Profiles(ctx).OnboardAsync(me, Onboarding(DateTime.UtcNow.Year - 10));
            Assert.Equal(SocialErrorTypes.Under18, result.ErrorType);
        }
        await using var check = CreateContext();
        Assert.False(await check.Set<UserProfile>().AnyAsync(p => p.UserId == me));
    }

    [IntegrationFact]
    public async Task Profile_edit_refuses_gender_and_birth()
    {
        var me = await AccountAsync();
        await using var ctx = CreateContext();
        Assert.True((await Profiles(ctx).OnboardAsync(me, Onboarding())).Ok);
        var edit = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Gender = SocialGenders.Male });
        Assert.Equal(SocialErrorTypes.IdentityLocked, edit.ErrorType);
        var birth = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { BirthYear = 1990 });
        Assert.Equal(SocialErrorTypes.IdentityLocked, birth.ErrorType);
    }

    [IntegrationFact]
    public async Task Admin_identity_correction_changes_the_row_and_writes_one_audit()
    {
        var me = await AccountAsync();
        var admin = Guid.NewGuid();
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).OnboardAsync(me, Onboarding())).Ok);
            var fixedRow = await Profiles(ctx).AdminSetIdentityAsync(admin, me,
                new AdminIdentityRequest { Gender = SocialGenders.Male, BirthYear = 1993, Reason = "Support ticket: wrong gender" });
            Assert.True(fixedRow.Ok, fixedRow.ErrorType);
            Assert.Equal((SocialGenders.Male, 5, 1993), (fixedRow.Value!.Gender, fixedRow.Value.BirthMonth, fixedRow.Value.BirthYear));
            Assert.Equal(SocialErrorTypes.ProfileRequired,
                (await Profiles(ctx).AdminSetIdentityAsync(admin, Guid.NewGuid(), new AdminIdentityRequest { Reason = "none" })).ErrorType);
        }
        await using var check = CreateContext();
        var audit = await check.Set<ProfileIdentityAudit>().AsNoTracking().SingleAsync(a => a.UserId == me);
        Assert.Equal((SocialGenders.Female, SocialGenders.Male), (audit.OldGender, audit.NewGender));
        Assert.Equal(((short)1995, (short)1993), (audit.OldBirthYear, audit.NewBirthYear));
        var account = await check.Set<RentNearBy.Core.Entities.User>().AsNoTracking().SingleAsync(u => u.Id == me);
        Assert.Equal((SocialGenders.Male, (short?)5, (short?)1993), (account.Gender, account.BirthMonth, account.BirthYear));
        Assert.Equal(admin, audit.AdminId);
        Assert.Equal(SocialGenders.Male, (await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).Gender);
    }

    [IntegrationFact]
    public async Task Admin_identity_correction_refuses_an_under_18_or_future_birth_and_stores_nothing()
    {
        var me = await AccountAsync();
        var admin = Guid.NewGuid();
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).OnboardAsync(me, Onboarding())).Ok);
            var young = await Profiles(ctx).AdminSetIdentityAsync(admin, me,
                new AdminIdentityRequest { BirthYear = DateTime.UtcNow.Year - 10, Reason = "typo" });
            Assert.Equal(SocialErrorTypes.Under18, young.ErrorType);
            Assert.Equal(400, SocialErrorTypes.StatusOf(young.ErrorType!));
            var future = await Profiles(ctx).AdminSetIdentityAsync(admin, me,
                new AdminIdentityRequest { BirthYear = 2099, Reason = "typo" });
            Assert.Equal(SocialErrorTypes.Under18, future.ErrorType);
        }
        await using var check = CreateContext();
        Assert.False(await check.Set<ProfileIdentityAudit>().AnyAsync(a => a.UserId == me));
        Assert.Equal((short)1995, (await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).BirthYear);
    }

    [IntegrationFact]
    public async Task Failed_profile_edit_writes_nothing_not_even_the_name()
    {
        var me = await AccountAsync();
        string? before;
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).OnboardAsync(me, Onboarding())).Ok);
            before = await ctx.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync();
        }
        await using (var ctx = CreateContext())
        {
            var bad = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Brand New", Interests = ["bad"] });
            Assert.Equal(SocialErrorTypes.InvalidProfile, bad.ErrorType);
        }
        await using (var check = CreateContext())
            Assert.Equal(before, await check.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
        await using (var ctx = CreateContext())
            Assert.True((await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Brand New" })).Ok);
        await using var after = CreateContext();
        Assert.Equal("Brand New", await after.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
    }

    [IntegrationTheory]
    [InlineData("me@gmail.com")]
    [InlineData("wa.me/919876543210")]
    [InlineData("https://example.com")]
    [InlineData("@myhandle")]
    public async Task Home_city_with_contact_details_is_text_not_allowed_and_never_stored(string city)
    {
        var me = await AccountAsync();
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).OnboardAsync(me, Onboarding())).Ok);
            var edit = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { HomeCityName = city });
            Assert.Equal(SocialErrorTypes.TextNotAllowed, edit.ErrorType);
            var state = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { HomeStateName = city });
            Assert.Equal(SocialErrorTypes.TextNotAllowed, state.ErrorType);
        }
        var other = await AccountAsync();
        await using (var ctx = CreateContext())
        {
            var onboarding = Onboarding();
            onboarding.HomeCityName = city;
            Assert.Equal(SocialErrorTypes.TextNotAllowed, (await Profiles(ctx).OnboardAsync(other, onboarding)).ErrorType);
        }
        await using var check = CreateContext();
        Assert.Null((await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).HomeCityName);
        Assert.False(await check.Set<UserProfile>().AnyAsync(p => p.UserId == other));
    }

    [IntegrationFact]
    public async Task Name_changes_once_every_14_days_and_the_onboarding_name_does_not_count()
    {
        var me = await AccountAsync();
        var clock = new MovableClock();
        var t0 = clock.Utc;
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx, clock).OnboardAsync(me, Onboarding())).Ok);
            Assert.Null((await Profiles(ctx, clock).GetMeAsync(me)).Profile!.NameChangeAllowedAt);
        }
        await using (var ctx = CreateContext())
        {
            var first = await Profiles(ctx, clock).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Asha One" });
            Assert.True(first.Ok, first.ErrorType);
            Assert.Equal(t0.AddDays(14), first.Value!.NameChangeAllowedAt);
        }
        clock.Utc = t0.AddDays(3);
        await using (var ctx = CreateContext())
        {
            var me1 = await Profiles(ctx, clock).GetMeAsync(me);
            Assert.Equal(t0.AddDays(14), me1.Profile!.NameChangeAllowedAt);
            var early = await Profiles(ctx, clock).UpdateProfileAsync(me,
                new UpdateSocialProfileRequest { Name = "Asha Two", About = "Changed together with the name." });
            Assert.Equal(SocialErrorTypes.NameChangeTooSoon, early.ErrorType);
            Assert.Equal(409, SocialErrorTypes.StatusOf(early.ErrorType!));
            Assert.Equal(t0.AddDays(14), NextAllowed(early.ErrorData));
        }
        await using (var check = CreateContext())
        {
            Assert.Equal("Asha One", await check.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
            var row = await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me);
            Assert.Equal(Onboarding().About, row.About);
            Assert.Equal(t0, row.NameChangedAt);
        }
        await using (var ctx = CreateContext())
        {
            // The same name again (the Edit profile save sends it every time) is not a change.
            var same = await Profiles(ctx, clock).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Asha One", About = "Only the about line changed." });
            Assert.True(same.Ok, same.ErrorType);
            Assert.Equal("Only the about line changed.", same.Value!.About);
            Assert.Equal(t0.AddDays(14), same.Value.NameChangeAllowedAt);
        }
        clock.Utc = t0.AddDays(14);
        await using (var ctx = CreateContext())
        {
            var later = await Profiles(ctx, clock).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Asha Two" });
            Assert.True(later.Ok, later.ErrorType);
            Assert.Equal(t0.AddDays(28), later.Value!.NameChangeAllowedAt);
        }
        await using var after = CreateContext();
        Assert.Equal("Asha Two", await after.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
    }

    [IntegrationFact]
    public async Task Admin_name_change_works_inside_the_lock_and_never_locks_the_user()
    {
        var me = await AccountAsync();
        var admin = Guid.NewGuid();
        var clock = new MovableClock();
        var t0 = clock.Utc;
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx, clock).OnboardAsync(me, Onboarding())).Ok);
            var byAdmin = await Profiles(ctx, clock).AdminSetIdentityAsync(admin, me, new AdminIdentityRequest { Name = "  Fixed By Support ", Reason = "Fake name" });
            Assert.True(byAdmin.Ok, byAdmin.ErrorType);
            Assert.Equal("Fixed By Support", byAdmin.Value!.Name);
            Assert.Equal(SocialGenders.Female, byAdmin.Value.Gender);
        }
        await using (var check = CreateContext())
        {
            Assert.Null((await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).NameChangedAt);
            var audit = await check.Set<ProfileIdentityAudit>().AsNoTracking().SingleAsync(a => a.UserId == me);
            Assert.Equal("Fixed By Support", audit.NewName);
            Assert.Equal((SocialGenders.Female, SocialGenders.Female), (audit.OldGender, audit.NewGender));
        }
        await using (var ctx = CreateContext())
        {
            Assert.Null((await Profiles(ctx, clock).GetMeAsync(me)).Profile!.NameChangeAllowedAt);
            var own = await Profiles(ctx, clock).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Asha Own" });
            Assert.True(own.Ok, own.ErrorType);
        }
        clock.Utc = t0.AddDays(2);
        await using (var ctx = CreateContext())
        {
            var again = await Profiles(ctx, clock).AdminSetIdentityAsync(admin, me, new AdminIdentityRequest { Name = "Second Fix", Reason = "Fake name again" });
            Assert.True(again.Ok, again.ErrorType);
            var blank = await Profiles(ctx, clock).AdminSetIdentityAsync(admin, me, new AdminIdentityRequest { Name = "\u200B ", Reason = "blank" });
            Assert.Equal(SocialErrorTypes.InvalidProfile, blank.ErrorType);
        }
        await using var final = CreateContext();
        Assert.Equal("Second Fix", await final.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
        Assert.Equal(t0, (await final.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).NameChangedAt);
        Assert.Equal(2, await final.Set<ProfileIdentityAudit>().CountAsync(a => a.UserId == me));
    }

    [IntegrationFact]
    public async Task Legacy_name_route_gate_keeps_the_rule_only_for_a_traveller_profile()
    {
        var clock = new MovableClock();
        var withProfile = await AccountAsync();
        var noProfile = await AccountAsync();
        await using (var ctx = CreateContext())
            Assert.True((await Profiles(ctx, clock).OnboardAsync(withProfile, Onboarding())).Ok);
        await using (var ctx = CreateContext())
        {
            var gate = new NameChangeGate(ctx, clock);
            Assert.Null(await gate.TryStampAsync(noProfile));
            Assert.Null(await gate.TryStampAsync(noProfile));
            Assert.Null(await gate.TryStampAsync(withProfile));
            Assert.Equal(clock.Utc.AddDays(14), await gate.TryStampAsync(withProfile));
        }
        await using var check = CreateContext();
        Assert.Equal(clock.Utc, (await check.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == withProfile)).NameChangedAt);
    }
}
