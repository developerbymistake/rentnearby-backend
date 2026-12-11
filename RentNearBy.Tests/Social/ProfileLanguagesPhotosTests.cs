using System.Reflection;
using System.Text.Json;
using Mapster;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social;

public class ProfileLanguagesPhotosTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);

    private static SocialOnboardingRequest Body(List<string>? languages) => new()
    {
        Gender = "Male", BirthMonth = 1, BirthYear = 1995, About = "Love the hills and long walks", Languages = languages,
    };

    [Fact]
    public void Catalog_has_the_thirteen_languages_and_limits_are_one_to_five()
    {
        Assert.Equal(13, SocialCatalog.Languages.Count);
        Assert.Equal((1, 5, 2, 3), (SocialLimits.LanguagesMin, SocialLimits.LanguagesMax, SocialLimits.PhotosMin, SocialLimits.PhotosMax));
    }

    public static TheoryData<string[]?> BadLists => new()
    {
        new[] { "Hindi", "English", "Punjabi", "Gujarati", "Marathi", "Bengali" },
        new[] { "Klingon" }, new[] { "Hindi", "Klingon" }, new[] { "hindi" },
    };

    [Theory]
    [MemberData(nameof(BadLists))]
    public void A_traveller_without_a_valid_language_list_is_refused_with_LanguagesRequired(string[]? languages)
    {
        var built = SocialProfileService.Build(Guid.NewGuid(), Body(languages?.ToList()), Today, traveller: true);
        Assert.Null(built.Profile);
        Assert.Equal(SocialErrorTypes.LanguagesRequired, built.ErrorType);
        Assert.Equal(400, SocialErrorTypes.StatusOf(SocialErrorTypes.LanguagesRequired));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_traveller_without_languages_is_accepted_and_stores_none(bool emptyList)
    {
        var built = SocialProfileService.Build(Guid.NewGuid(), Body(emptyList ? [] : null), Today, traveller: true);
        Assert.Null(built.ErrorType);
        Assert.Empty(built.Profile!.Languages);
    }

    // The About rule UpdateProfileAsync applies: an emptied field is stored as empty, not refused.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B \u200B")]
    public void An_emptied_about_on_update_is_accepted_and_stored_empty(string about)
    {
        var cleaned = SocialProfileService.CleanAbout(about);
        Assert.Null(cleaned.Error);
        Assert.Equal(string.Empty, cleaned.Text);
    }

    [Fact]
    public void A_short_about_on_update_is_still_refused()
        => Assert.Equal(SocialErrorTypes.InvalidProfile, SocialProfileService.CleanAbout("Too short").Error!.ErrorType);

    [Fact]
    public void The_account_gender_and_birth_win_and_about_is_optional()
    {
        var built = SocialProfileService.Build(Guid.NewGuid(), new SocialOnboardingRequest(), Today, traveller: true,
            accountGender: "Female", accountBirth: (3, 1990));
        Assert.Null(built.ErrorType);
        Assert.Equal(("Female", (short)3, (short)1990, ""),
            (built.Profile!.Gender, built.Profile.BirthMonth, built.Profile.BirthYear, built.Profile.About));
        var withBody = SocialProfileService.Build(Guid.NewGuid(), Body(null), Today, traveller: true, accountGender: "Female", accountBirth: (3, 1990)).Profile!;
        Assert.Equal(("Female", (short)3, (short)1990), (withBody.Gender, withBody.BirthMonth, withBody.BirthYear));
    }

    [Fact]
    public void No_gender_or_no_birth_anywhere_is_refused()
    {
        var none = SocialProfileService.Build(Guid.NewGuid(), new SocialOnboardingRequest(), Today, traveller: true);
        Assert.Equal(SocialErrorTypes.InvalidProfile, none.ErrorType);
        Assert.Contains("gender", System.Text.Json.JsonSerializer.Serialize(none.ErrorData));
        foreach (var body in new[] { new SocialOnboardingRequest(), new SocialOnboardingRequest { BirthYear = 1995 }, new SocialOnboardingRequest { BirthMonth = 5 } })
        {
            var refused = SocialProfileService.Build(Guid.NewGuid(), body, Today, traveller: true, accountGender: "Male");
            Assert.Equal(SocialErrorTypes.InvalidProfile, refused.ErrorType);
            Assert.Contains("birth", System.Text.Json.JsonSerializer.Serialize(refused.ErrorData));
        }
    }

    [Fact]
    public void A_traveller_with_one_to_five_catalog_languages_is_stored_trimmed_and_distinct()
    {
        var one = SocialProfileService.Build(Guid.NewGuid(), Body(["Hindi"]), Today, traveller: true);
        Assert.Equal(["Hindi"], one.Profile!.Languages);
        var five = SocialProfileService.Build(Guid.NewGuid(), Body(["Hindi", " English ", "Tamil", "Odia", "Nepali", "Hindi"]), Today, traveller: true);
        Assert.Equal(["Hindi", "English", "Tamil", "Odia", "Nepali"], five.Profile!.Languages);
    }

    [Fact]
    public void The_signup_request_carries_gender_and_birth_but_no_profile_block_so_the_profile_is_only_created_by_onboarding()
    {
        var names = typeof(RentNearBy.Core.DTOs.Requests.PhoneOnboardingRequest).GetProperties().Select(p => p.Name).ToHashSet();
        foreach (var field in new[] { "Gender", "BirthMonth", "BirthYear" })
            Assert.Contains(field, names);
        foreach (var field in new[] { "Interests", "Skills", "About", "HomeCityName", "HomeStateName", "Languages" })
            Assert.DoesNotContain(field, names);
    }

    [Fact]
    public void An_owner_account_needs_no_language_and_stores_none()
    {
        var built = SocialProfileService.Build(Guid.NewGuid(), Body(null), Today, traveller: false);
        Assert.NotNull(built.Profile);
        Assert.Empty(built.Profile!.Languages);
        Assert.Empty(SocialProfileService.Build(Guid.NewGuid(), Body(["Hindi"]), Today, traveller: false).Profile!.Languages);
    }

    [Fact]
    public void Under_18_and_the_other_field_errors_still_come_first_for_a_traveller()
    {
        var young = Body(null);
        young.BirthYear = 2020;
        Assert.Equal(SocialErrorTypes.Under18, SocialProfileService.Build(Guid.NewGuid(), young, Today, traveller: true).ErrorType);
        var badInterest = Body(["Hindi"]);
        badInterest.Interests = ["Treks"];
        Assert.Equal(SocialErrorTypes.InvalidProfile, SocialProfileService.Build(Guid.NewGuid(), badInterest, Today, traveller: true).ErrorType);
    }

    [Fact]
    public void PhotosRequired_is_a_400_with_its_own_type()
    {
        Assert.Equal(400, SocialErrorTypes.StatusOf(SocialErrorTypes.PhotosRequired));
        Assert.NotEqual(SocialErrorTypes.InvalidProfile, SocialErrorTypes.PhotosRequired);
    }

    private static string Sql(Type owner, string field)
        => (string)owner.GetField(field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void Onboard_insert_names_the_NOT_NULL_Languages_column_and_binds_it()
    {
        var sql = SocialProfileService.OnboardSql;
        Assert.Contains("\"Skills\", \"Languages\"", sql);
        Assert.Contains("@skills, @languages", sql);
        var columns = sql.Split("(\"UserId\"")[1].Split(')')[0].Split(',').Length;
        var values = sql.Split("SELECT ")[1].Split(" WHERE")[0].Split(',').Length;
        Assert.Equal(columns, values);
    }

    [Fact]
    public void Onboard_facts_read_the_seeker_role_and_the_photo_count_in_one_statement()
    {
        var sql = SocialProfileService.OnboardFactsSql;
        Assert.Contains(UserRoles.SeekerId.ToString(), sql);
        Assert.Contains("\"UserPhotos\"", sql);
        Assert.Contains("\"IsSeeker\"", sql);
        Assert.Contains("\"Photos\"", sql);
    }

    [Fact]
    public void Traveller_profile_sql_reads_tick_languages_and_the_ordered_photos_in_its_one_statement()
    {
        var sql = SocialProfileService.TravellerSql;
        Assert.Contains("u.\"FaceStatus\" = 'Verified'", sql);
        Assert.Contains("p.\"Languages\"", sql);
        Assert.Contains("FROM \"UserPhotos\" ph WHERE ph.\"UserId\" = u.\"Id\" ORDER BY ph.\"Position\"", sql);
        Assert.Equal(1, sql.Split("SELECT u.\"Id\" AS \"UserId\"").Length - 1);
    }

    [Theory]
    [InlineData("OwnerRowSql")]
    [InlineData("MembersSql")]
    public void Who_is_going_rows_read_the_tick_from_the_user_row(string field)
        => Assert.Contains("(u.\"FaceStatus\" = 'Verified') AS \"Verified\"", Sql(typeof(TripMemberService), field));

    [Fact]
    public void A_blocked_who_is_going_row_never_carries_the_tick()
    {
        var row = TripMemberService.ToRow(new TripMemberService.MemberRow { Blocked = true, Verified = true, JoinedVia = "Link" },
            Guid.NewGuid(), new Dictionary<Guid, FriendStateDto>(), Today, false);
        Assert.False(row.Verified);
        var open = TripMemberService.ToRow(new TripMemberService.MemberRow { Verified = true, JoinedVia = "Link", PUserId = Guid.NewGuid(), PName = "Neha" },
            Guid.NewGuid(), new Dictionary<Guid, FriendStateDto>(), Today, false);
        Assert.True(open.Verified);
    }

    [Fact]
    public void Portrait_cards_and_person_rows_have_no_tick_or_face_status()
    {
        foreach (var type in new[] { typeof(PersonLiteDto), typeof(PersonCardDto), typeof(SocialPersonDto) })
        {
            var names = type.GetProperties().Select(p => p.Name).ToList();
            Assert.DoesNotContain("Verified", names);
            Assert.DoesNotContain("FaceStatus", names);
        }
    }

    [Fact]
    public void User_facing_dtos_carry_no_face_secrets()
    {
        string[] banned = ["Embedding", "Selfie", "Integrity", "DeviceHash", "Latitude", "Longitude", "Location"];
        foreach (var type in new[] { typeof(TravellerProfileDto), typeof(MyProfileDto), typeof(SocialMeDto), typeof(UserDto), typeof(MemberRowDto), typeof(ProfilePhotoDto) })
            foreach (var name in type.GetProperties().Select(p => p.Name))
                Assert.DoesNotContain(banned, b => name.Contains(b, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Traveller_dto_keeps_sending_age_and_the_photo_wire_names()
    {
        var dto = new TravellerProfileDto { Age = 27, Verified = true, Photos = [new ProfilePhotoDto { Position = 1, Url = "u" }], Languages = ["Hindi"] };
        var json = JsonDocument.Parse(JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;
        Assert.Equal(27, json.GetProperty("age").GetInt32());
        Assert.True(json.GetProperty("verified").GetBoolean());
        Assert.Equal(1, json.GetProperty("photos")[0].GetProperty("position").GetInt32());
        Assert.Equal("u", json.GetProperty("photos")[0].GetProperty("url").GetString());
        Assert.Equal("Hindi", json.GetProperty("languages")[0].GetString());
    }

    [Fact]
    public void User_dto_maps_the_face_status_and_leaves_photos_to_the_handler()
    {
        MappingsOnce.Ensure();
        var dto = new User { Id = Guid.NewGuid(), PhoneNumber = "9876543210", FaceStatus = FaceStatuses.Verified }.Adapt<UserDto>();
        Assert.Equal(FaceStatuses.Verified, dto.FaceStatus);
        Assert.Empty(dto.Photos);
        Assert.Equal(FaceStatuses.None, new UserDto().FaceStatus);
    }

    [Fact]
    public void MeHead_defaults_keep_every_existing_caller_valid_and_social_me_defaults_to_no_photos()
    {
        Assert.Equal((FaceStatuses.None, 0), (new SocialMeDto().FaceStatus, new SocialMeDto().PhotoCount));
        var json = JsonSerializer.Serialize(new SocialMeDto(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"faceStatus\":\"None\"", json);
        Assert.Contains("\"photoCount\":0", json);
    }
}
