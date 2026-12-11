using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// Privacy by type: the allowed property names of every DTO another person may receive are pinned. A new property fails
// here first, so nothing private rides out by accident.
public class OutingDtoPrivacyGuardTests
{
    private static string[] Names(Type t) => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static string[] Sorted(params string[] names) => names.OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void PersonLite_AllowedProperties()
        => Assert.Equal(Sorted("UserId", "Name", "PhotoUrl", "Initial", "Age", "HomeCity", "Level", "Plus", "ActiveLine", "Username"), Names(typeof(PersonLiteDto)));

    [Fact]
    public void Card_AllowedProperties()
        => Assert.Equal(
            Sorted("TripId", "Kind", "Title", "City", "When", "PlaceName", "Seats", "SeatsLeft", "GoingCount", "JoinGender", "Visibility", "Owner",
                "MyState", "Status", "Locked", "LockReason", "ReadOnly", "CreatedAt", "CoverUrl", "Spot", "WaitingRequests", "MeetName"),
            Names(typeof(OutingCardDto)));

    [Fact]
    public void Page_AllowedProperties()
    {
        Assert.Equal(Sorted("About", "Point", "Place", "Viewer", "GoingPreview", "ShareUrl", "Version", "Member", "Meet"), Names(typeof(OutingPageDto)));
        Assert.Equal(Sorted("Name", "Detail", "Landmark", "Latitude", "Longitude"), Names(typeof(OutingMeetDto)));
        Assert.Equal(typeof(OutingCardDto), typeof(OutingPageDto).BaseType);
        Assert.Equal(Sorted("Role", "CanRequest", "CanJoin", "CanCancelRequest", "NotOpenReason", "AvailableAt", "RequestId", "InviteMemberId"),
            Names(typeof(OutingViewerDto)));
        Assert.Equal(Sorted("ChatRoomId", "ChatOpenUntil", "WaitingRequests", "PlacesCount", "PlacesVersion", "ExpenseCount", "Adults", "Children", "Hidden",
            "Arrange", "Money"),
            Names(typeof(OutingMemberBlockDto)));
        Assert.Equal(Sorted("Show", "CanRequestTaxi"), Names(typeof(OutingArrangeDto)));
        Assert.Equal(Sorted("State", "Amount", "People", "Name", "Frozen", "CanAdd"), Names(typeof(TripMoneyStateDto)));
    }

    // A visitor learns faces only: no id, no name.
    [Fact]
    public void GoingPreview_HasNoIdAndNoName()
        => Assert.Equal(Sorted("PhotoUrl", "Initial"), Names(typeof(GoingFaceDto)));

    [Fact]
    public void JoinAndMemberRows_AllowedProperties()
    {
        Assert.Equal(Sorted("RequestId", "Person", "IsFriend", "ViaLink", "Note", "CreatedAt"), Names(typeof(JoinRequestRowDto)));
        Assert.Equal(Sorted("UserId", "Name", "PhotoUrl", "Initial", "Role", "JoinedVia", "Friend", "Age", "HomeCity", "Verified"), Names(typeof(MemberRowDto)));
        Assert.Equal(Sorted("Person", "RemovedAt"), Names(typeof(BannedMemberDto)));
        Assert.Equal(Sorted("State", "RequestId", "TripId"), Names(typeof(JoinResultDto)));
    }

    [Fact]
    public void Invites_AllowedProperties()
    {
        Assert.Equal(Sorted("Person", "State", "Reason"), Names(typeof(InviteCandidateDto)));
        Assert.Equal(Sorted("MemberId", "Outing", "InvitedBy", "CreatedAt"), Names(typeof(InviteDto)));
        Assert.Equal(Sorted("Url", "ExpiresAt", "UsesLeft"), Names(typeof(InviteLinkDto)));
        Assert.Equal(Sorted("Outing", "CanRedeem", "RedeemMode", "Reason", "About"), Names(typeof(InvitePreviewDto)));
    }

    [Fact]
    public void LimitsAndLocks_AllowedProperties()
    {
        Assert.Equal(Sorted("Kind", "Limit", "Used", "Locked", "FreeLimit", "PaidLimit", "CanUpgrade", "PlanState", "EndsAt"), Names(typeof(LimitData)));
        Assert.Equal(Sorted("Items", "FreePlans", "FreeEvents", "FreeRides"), Names(typeof(LockedItemsDto)));
        Assert.Equal(Sorted("TripId", "Kind", "Title", "When", "GoingCount", "LockedAt", "LockReason"), Names(typeof(LockedItemDto)));
    }

    [Fact]
    public void Friends_AllowedProperties()
    {
        Assert.Equal(Sorted("State", "RequestId", "AvailableAt", "RetryAfterSeconds"), Names(typeof(FriendStateDto)));
        Assert.Equal(Sorted("Used", "Max", "AvailableAt", "Waiting", "WaitingMax", "WaitingFreesAt", "CanUpgrade", "HeldUntil", "ServerNow"),
            Names(typeof(FriendQuotaDto)));
        Assert.Equal(Sorted("Person", "Since"), Names(typeof(FriendItemDto)));
        Assert.Equal(Sorted("RequestId", "Person", "CreatedAt"), Names(typeof(ReceivedFriendRequestDto)));
        Assert.Equal(Sorted("RequestId", "Person", "State", "CreatedAt", "ExpiresAt", "CanCancel"), Names(typeof(SentFriendRequestDto)));
        Assert.Equal(Sorted("ToUserId", "ClientRequestId", "Source"), Names(typeof(SendFriendRequestBody)));
    }

    [Fact]
    public void InboxAndNotices_AllowedProperties()
    {
        Assert.Equal(Sorted("Kind", "Id", "Person", "TripId", "TripTitle", "TripKind", "Note", "CreatedAt"), Names(typeof(RequestInboxRowDto)));
        Assert.Equal(Sorted("Id", "Kind", "Actor", "TripId", "TripTitle", "TripKind", "CreatedAt", "Read", "Count", "PlaceName"), Names(typeof(NoticeRowDto)));
        Assert.Equal(Sorted("TripId", "Scope"), Names(typeof(PlanChangedDto)));
    }

    // /social/me: limits, counts, plus, eventCity, eventDistrict, serverNow; no friend quota and no static catalog.
    [Fact]
    public void SocialMe_AllowedProperties()
    {
        Assert.Equal(Sorted("GuidelinesAccepted", "FaceStatus", "PhotoCount", "FaceGate", "Profile", "Limits", "Counts", "Plus", "EventCity", "EventDistrict", "ServerNow"), Names(typeof(SocialMeDto)));
        Assert.Equal(Sorted("Plans", "Events", "Rides", "JoinRequests", "PlanState", "GenderOnlyTrips", "WomenOnlyOpen", "NearMe", "TravelMode", "ProfileViews", "GroupChat",
            "PeopleSearch", "CanUpgrade"),
            Names(typeof(SocialLimitsDto)));
        Assert.Equal(Sorted("Limit", "Used", "Locked", "FreeLimit", "PaidLimit"), Names(typeof(ItemLimitDto)));
        Assert.Equal(Sorted("Friends", "FriendRequests", "JoinRequests", "Invites", "ChatUnread", "ProfileViews", "JoinedPlans", "JoinedEvents", "JoinedRides"), Names(typeof(SocialMeCountsDto)));
        Assert.Equal(Sorted("IsPlus", "ShowBadge"), Names(typeof(PlusStateDto)));
        var profile = Names(typeof(MyProfileDto));
        foreach (var gone in new[] { "NotifyFollows", "NotifyFollowedTrips", "Counters", "PublicTrips" })
            Assert.DoesNotContain(gone, profile);
        foreach (var kept in new[] { "Gender", "NotifyFriends", "NotifyPlanUpdates", "NotifyProfileViews", "NotifyNearbyTrips", "NotifyMessages" })
            Assert.Contains(kept, profile);
    }

    // Another person's profile: photo, name, age, home city, About, Interests, Skills, the friend state, the Plus badge. Nothing else.
    [Fact]
    public void OtherProfile_AllowedProperties()
        => Assert.Equal(
            Sorted("UserId", "Name", "PhotoUrl", "Initial", "Age", "Plus", "Friend", "PrivateProfile", "Verified", "Photos", "Username", "HomeCity", "About", "Interests",
                "Skills", "Languages"),
            Names(typeof(TravellerProfileDto)));

    [Fact]
    public void ProfileViews_AllowedProperties()
    {
        Assert.Equal(Sorted("Count", "Plus", "Items", "NextCursor"), Names(typeof(ProfileViewsDto)));
        Assert.Equal(Sorted("ViewedAt", "Person"), Names(typeof(ProfileViewItemDto)));
    }

    [Fact]
    public void Privacy_EventCity_Feedback_AllowedProperties()
    {
        Assert.Equal(Sorted("IsPrivate", "MessagePolicy", "NotifyMessages", "NotifyFriends", "NotifyPlanUpdates", "NotifyNearbyTrips", "NotifyProfileViews"),
            Names(typeof(UpdatePrivacyRequest)));
        Assert.Equal(Sorted("EventCity", "Available", "WithinGuard", "ChangeAvailableAt", "District", "InDistrict"), Names(typeof(EventCityDto)));
        Assert.Equal(Sorted("Latitude", "Longitude"), Names(typeof(EventCityRequest)));
        Assert.Equal(Sorted("Text", "ClientRequestId"), Names(typeof(FeedbackRequest)));
        Assert.Equal(Sorted("Id", "UserId", "Name", "Text", "AppVersion", "CreatedAt"), Names(typeof(AdminFeedbackRowDto)));
    }

    [Fact]
    public void CreateAndEventCity_AllowedProperties()
    {
        Assert.Equal(
            Sorted("ClientTripId", "Kind", "Title", "About", "Seats", "JoinGender", "Visibility", "CityKey", "When", "EventAt", "DevicePoint", "SpotId", "Meet"),
            Names(typeof(CreateTripRequest)));
        Assert.Equal(Sorted("Name", "Detail", "Landmark", "Latitude", "Longitude"), Names(typeof(MeetPointRequest)));
        Assert.Equal(Sorted("District", "DistrictId", "Items"), Names(typeof(DistrictCitiesDto)));
        Assert.Equal(Sorted("When", "Adults", "Children", "Version"), Names(typeof(TravelRequest)));
        Assert.Equal(Sorted("Available", "WithinGuard", "City"), Names(typeof(NearestCityDto)));
    }

    // No DTO of the three namespaces may carry a contact, a birth field, a raw point of a person or a district.
    [Fact]
    public void NoOutingOrFriendDto_CarriesPrivateData()
    {
        string[] banned =
        [
            "Phone", "PhoneNumber", "Mobile", "Email", "BirthMonth", "BirthYear", "DateOfBirth", "DistrictId", "LastDistrictId", "DeviceToken",
            "IsPublic", "InviteCode", "PlanJson", "FollowsMe", "IFollow", "MutualCount", "Followers", "Following", "Tier",
        ];
        var types = typeof(OutingCardDto).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(OutingCardDto).Namespace || t.Namespace == typeof(FriendStateDto).Namespace)
            .Concat([typeof(TravellerProfileDto), typeof(ProfileViewsDto), typeof(ProfileViewItemDto), typeof(SocialMeCountsDto), typeof(SocialLimitsDto)]);
        foreach (var type in types)
            foreach (var name in type.GetProperties().Select(p => p.Name))
                // The caller's own district of a point he sent: the create screen checks the pin of an event against it.
                Assert.False(banned.Contains(name) && !(type == typeof(DistrictCitiesDto) && name == "DistrictId"), $"{type.Name}.{name}");
    }

    [Fact]
    public void BirthFields_ExistOnlyOnTheOwnProfile_TheOnboardingBodies_AndTheAdminIdentityRoute()
    {
        var holders = typeof(SocialMeDto).Assembly.GetTypes()
            .Where(t => t.Namespace != null && t.Namespace.StartsWith("RentNearBy.Core.DTOs", StringComparison.Ordinal))
            .Where(t => t.GetProperty("BirthYear") != null)
            .Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(Sorted("MyProfileDto", "PhoneOnboardingRequest", "SocialOnboardingRequest", "UpdateSocialProfileRequest", "AdminIdentityRequest", "AdminIdentityDto"), holders);
    }

    // Request bodies refuse unknown members: an immutable field in a body is a 400, never an ignored field.
    [Theory]
    [InlineData(typeof(CreateTripRequest))]
    [InlineData(typeof(UpdateTripRequest))]
    [InlineData(typeof(TravelRequest))]
    [InlineData(typeof(WhenRequest))]
    [InlineData(typeof(DevicePointRequest))]
    [InlineData(typeof(NearestCityRequest))]
    [InlineData(typeof(PutPlacesRequest))]
    [InlineData(typeof(PlaceRefItemRequest))]
    [InlineData(typeof(JoinRequestBody))]
    [InlineData(typeof(RedeemInviteRequest))]
    [InlineData(typeof(InvitePreviewRequest))]
    [InlineData(typeof(ChatMuteRequest))]
    [InlineData(typeof(FeedbackRequest))]
    [InlineData(typeof(SendFriendRequestBody))]
    [InlineData(typeof(FindFriendRequest))]
    [InlineData(typeof(EventCityRequest))]
    [InlineData(typeof(PlusBadgeRequest))]
    public void RequestBodies_DisallowUnknownMembers(Type body)
    {
        var attribute = body.GetCustomAttribute<JsonUnmappedMemberHandlingAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal(JsonUnmappedMemberHandling.Disallow, attribute.UnmappedMemberHandling);
    }

    [Theory]
    [InlineData("{\"version\":3,\"isPublic\":true}")]
    [InlineData("{\"version\":3,\"visibility\":\"public\"}")]
    [InlineData("{\"version\":3,\"joinGender\":\"F\"}")]
    [InlineData("{\"version\":3,\"cityKey\":210000001}")]
    [InlineData("{\"version\":3,\"kind\":\"event\"}")]
    [InlineData("{\"version\":3,\"when\":{\"mode\":\"exact\"}}")]
    [InlineData("{\"version\":3,\"placeName\":\"Any text\"}")]
    public void AnEditBody_WithAnImmutableOrUnknownMember_FailsToBind(string json)
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UpdateTripRequest>(json, OutingModel.Wire));

    [Fact]
    public void ACreateBody_WithIsPublic_FailsToBind()
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CreateTripRequest>(
            "{\"clientTripId\":\"ffffffff-ffff-4fff-8fff-ffffffffffff\",\"kind\":\"plan\",\"isPublic\":true}", OutingModel.Wire));

    // The non-owner card: no locked, no lockReason; the owner card: no readOnly. Null members are left out of the JSON.
    [Fact]
    public void LockFields_AreAbsentFromTheJson_WhenNotSet()
    {
        var visitor = JsonSerializer.Serialize(new OutingCardDto { MyState = "none", ReadOnly = true }, OutingModel.Wire);
        Assert.DoesNotContain("\"locked\"", visitor);
        Assert.DoesNotContain("lockReason", visitor);
        Assert.Contains("\"readOnly\":true", visitor);
        foreach (var word in new[] { "lock", "subscri", "billing", "upgrade", "plus\":true" })
            Assert.DoesNotContain(word, visitor, StringComparison.OrdinalIgnoreCase);

        var owner = JsonSerializer.Serialize(new OutingCardDto { MyState = "owner", Locked = true, LockReason = "plan" }, OutingModel.Wire);
        Assert.Contains("\"locked\":true", owner);
        Assert.Contains("\"lockReason\":\"plan\"", owner);
        Assert.DoesNotContain("readOnly", owner);
    }

    [Fact]
    public void VisitorPage_HasNoMemberBlock_AndPrivatePage_NoShareUrl()
    {
        var page = JsonSerializer.Serialize(new OutingPageDto { MyState = "none", ReadOnly = false }, OutingModel.Wire);
        Assert.DoesNotContain("\"member\"", page);
        Assert.DoesNotContain("chatRoomId", page);
        Assert.DoesNotContain("shareUrl", page);
        Assert.DoesNotContain("\"place\"", page);
    }

    [Fact]
    public void Username_IsLeftOut_UnlessSet()
    {
        Assert.DoesNotContain("username", JsonSerializer.Serialize(new PersonLiteDto { Name = "Aman" }, OutingModel.Wire));
        Assert.Contains("\"username\":\"Bakhli#12345678\"", JsonSerializer.Serialize(new PersonLiteDto { Username = "Bakhli#12345678" }, OutingModel.Wire));
    }

    // A free caller's profile-view row carries the time only.
    [Fact]
    public void FreeProfileViewRow_IsATimeOnly()
        => Assert.Equal("{\"viewedAt\":\"2026-12-02T05:10:00Z\"}",
            JsonSerializer.Serialize(new ProfileViewItemDto { ViewedAt = Dates.Utc(2026, 12, 2, 5, 10) }, OutingModel.Wire));

    [Fact]
    public void PrivateProfile_SendsPhotoNameAgeOnly()
    {
        var json = JsonSerializer.Serialize(new TravellerProfileDto { Name = "Kabir", Age = 31, PrivateProfile = true }, OutingModel.Wire);
        Assert.DoesNotContain("about", json);
        Assert.DoesNotContain("interests", json);
        Assert.DoesNotContain("skills", json);
        Assert.Contains("\"privateProfile\":true", json);
    }
}
