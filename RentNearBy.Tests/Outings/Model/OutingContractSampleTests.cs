using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// One JSON sample per DTO (Samples/, the same files as build/contract_samples that the app lane copies). A request sample
// must bind with unknown members refused; a response sample must equal what the DTO serialises, member for member.
public class OutingContractSampleTests
{
    private static readonly Dictionary<string, Type> Types = new()
    {
        ["CreateTripRequest"] = typeof(CreateTripRequest),
        ["UpdateTripRequest"] = typeof(UpdateTripRequest),
        ["DistrictCitiesDto"] = typeof(DistrictCitiesDto),
        ["NearestCityRequest"] = typeof(NearestCityRequest),
        ["NearestCityDto"] = typeof(NearestCityDto),
        ["TravelRequest"] = typeof(TravelRequest),
        ["PersonLiteDto"] = typeof(PersonLiteDto),
        ["OutingCardDto"] = typeof(OutingCardDto),
        ["OutingPageDto"] = typeof(OutingPageDto),
        ["PageDto<OutingCardDto>"] = typeof(PageDto<OutingCardDto>),
        ["OutingPlacesDto"] = typeof(OutingPlacesDto),
        ["PutPlacesRequest"] = typeof(PutPlacesRequest),
        ["LimitData"] = typeof(LimitData),
        ["LockedItemsDto"] = typeof(LockedItemsDto),
        ["SocialMeDto"] = typeof(SocialMeDto),
        ["EventCityRequest"] = typeof(EventCityRequest),
        ["EventCityDto"] = typeof(EventCityDto),
        ["PlusBadgeRequest"] = typeof(PlusBadgeRequest),
        ["UpdatePrivacyRequest"] = typeof(UpdatePrivacyRequest),
        ["ProfileViewsDto"] = typeof(ProfileViewsDto),
        ["TravellerProfileDto"] = typeof(TravellerProfileDto),
        ["JoinRequestBody"] = typeof(JoinRequestBody),
        ["JoinResultDto"] = typeof(JoinResultDto),
        ["JoinRequestRowDto"] = typeof(JoinRequestRowDto),
        ["MemberRowDto"] = typeof(MemberRowDto),
        ["BannedMemberDto"] = typeof(BannedMemberDto),
        ["InviteCandidateDto"] = typeof(InviteCandidateDto),
        ["InviteDto"] = typeof(InviteDto),
        ["InviteLinkDto"] = typeof(InviteLinkDto),
        ["InvitePreviewRequest"] = typeof(InvitePreviewRequest),
        ["InvitePreviewDto"] = typeof(InvitePreviewDto),
        ["RedeemInviteRequest"] = typeof(RedeemInviteRequest),
        ["FriendStateDto"] = typeof(FriendStateDto),
        ["FriendQuotaDto"] = typeof(FriendQuotaDto),
        ["FriendItemDto"] = typeof(FriendItemDto),
        ["ReceivedFriendRequestDto"] = typeof(ReceivedFriendRequestDto),
        ["SentFriendRequestDto"] = typeof(SentFriendRequestDto),
        ["SendFriendRequestBody"] = typeof(SendFriendRequestBody),
        ["FriendRequestCreatedDto"] = typeof(FriendRequestCreatedDto),
        ["RequestInboxRowDto"] = typeof(RequestInboxRowDto),
        ["NoticeRowDto"] = typeof(NoticeRowDto),
        ["ChatMuteRequest"] = typeof(ChatMuteRequest),
        ["PlanChangedDto"] = typeof(PlanChangedDto),
        ["FeedbackRequest"] = typeof(FeedbackRequest),
        ["PageDto<AdminFeedbackRowDto>"] = typeof(PageDto<AdminFeedbackRowDto>),
    };

    public static TheoryData<string, string, string> Typed()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (file, entry) in OutingModel.Sample("_index.json")["typed"]!.AsObject())
            data.Add(file, (string)entry!["type"]!, (string)entry["role"]!);
        return data;
    }

    [Fact]
    public void Index_NamesOnlyKnownTypes_AndEveryTypeHasASample()
    {
        var used = OutingModel.Sample("_index.json")["typed"]!.AsObject().Select(p => (string)p.Value!["type"]!).ToHashSet();
        foreach (var type in used) Assert.True(Types.ContainsKey(type), type);
        foreach (var type in Types.Keys) Assert.Contains(type, used);
    }

    [Fact]
    public void EverySampleFile_IsInTheIndex()
    {
        var index = OutingModel.Sample("_index.json");
        var listed = index["typed"]!.AsObject().Select(p => p.Key)
            .Concat(index["wireOnly"]!.AsArray().Select(n => (string)n!))
            .Concat(index["errors"]!.AsArray().Select(n => (string)n!))
            .Append("_index.json")
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var onDisk = Directory.EnumerateFiles(OutingModel.SamplesDir, "*.json").Select(Path.GetFileName).Select(n => n!)
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(listed, onDisk);
    }

    // Unknown members are refused for every type here, so a sample member that no DTO property carries fails the bind.
    [Theory]
    [MemberData(nameof(Typed))]
    public void Sample_BindsToItsDto_WithNoUnknownMember(string file, string type, string role)
    {
        var dto = JsonSerializer.Deserialize(OutingModel.SampleText(file), Types[type], OutingModel.Strict);
        Assert.NotNull(dto);
        Assert.Contains(role, new[] { "request", "response" });
    }

    // What the server sends is exactly the sample: same members, same values, and an "absent" member really absent.
    [Theory]
    [MemberData(nameof(Typed))]
    public void ResponseSample_EqualsTheSerialisedDto(string file, string type, string role)
    {
        if (role != "response") return;
        var sample = OutingModel.Sample(file);
        var dto = JsonSerializer.Deserialize(OutingModel.SampleText(file), Types[type], OutingModel.Strict);
        var written = JsonNode.Parse(JsonSerializer.Serialize(dto, Types[type], OutingModel.Wire))!;
        Assert.True(JsonNode.DeepEquals(sample, written), $"{file}\nsample:  {sample.ToJsonString()}\nwritten: {written.ToJsonString()}");
    }

    // ------------------------------------------------------------------------------------------- visibility on the wire

    [Theory]
    [InlineData("create_plan_exact_request.json", "public")]
    [InlineData("create_plan_rough_request.json", "friends")]
    [InlineData("create_event_request.json", "private")]
    public void CreateSamples_CarryVisibility_NeverIsPublic(string file, string visibility)
    {
        var sample = OutingModel.Sample(file).AsObject();
        Assert.Equal(visibility, (string)sample["visibility"]!);
        Assert.False(sample.ContainsKey("isPublic"));
    }

    [Fact]
    public void NoSample_CarriesIsPublic()
    {
        foreach (var file in Directory.EnumerateFiles(OutingModel.SamplesDir, "*.json"))
            Assert.DoesNotContain("isPublic", File.ReadAllText(file), StringComparison.OrdinalIgnoreCase);
    }

    // Friends outing seen by a friend of the owner: a visitor who joins with one tap.
    [Fact]
    public void FriendsOutingPage_IsAVisitorWithCanJoin()
    {
        var page = OutingModel.Sample("friends_outing_page.json");
        Assert.Equal("friends", (string)page["visibility"]!);
        Assert.Equal("visitor", (string)page["viewer"]!["role"]!);
        Assert.True((bool)page["viewer"]!["canJoin"]!);
        Assert.False((bool)page["viewer"]!["canRequest"]!);
        Assert.False(page.AsObject().ContainsKey("member"));
        Assert.EndsWith("/go/o/" + (string)page["tripId"]!, (string)page["shareUrl"]!);
    }

    // ------------------------------------------------------------------------------------------------ owner vs the rest

    [Theory]
    [InlineData("outing_card_visitor.json")]
    [InlineData("outing_card_visitor_read_only.json")]
    [InlineData("outing_card_rough.json")]
    [InlineData("outing_card_event.json")]
    [InlineData("outing_page_visitor.json")]
    [InlineData("outing_page_member.json")]
    [InlineData("outing_page_invitee.json")]
    [InlineData("friends_outing_page.json")]
    public void NonOwnerCard_HasNoLocked_AndCarriesReadOnly(string file)
    {
        var card = OutingModel.Sample(file).AsObject();
        Assert.NotEqual("owner", (string)card["myState"]!);
        Assert.False(card.ContainsKey("locked"));
        Assert.False(card.ContainsKey("lockReason"));
        Assert.True(card.ContainsKey("readOnly"));
        Assert.DoesNotContain("subscri", card.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("outing_card_owner.json", false, null)]
    [InlineData("outing_card_owner_locked.json", true, "plan")]
    [InlineData("outing_card_owner_over_limit.json", true, "overLimit")]
    public void OwnerCard_CarriesLocked_AndNoReadOnly(string file, bool locked, string? reason)
    {
        var card = OutingModel.Sample(file).AsObject();
        Assert.Equal("owner", (string)card["myState"]!);
        Assert.Equal(locked, (bool)card["locked"]!);
        Assert.Equal(reason, (string?)card["lockReason"]);
        Assert.False(card.ContainsKey("readOnly"));
    }

    // member is ABSENT for a visitor and an invitee; a private outing has no share link.
    [Theory]
    [InlineData("outing_page_owner.json", true, true)]
    [InlineData("outing_page_member.json", true, true)]
    [InlineData("outing_page_visitor.json", false, true)]
    [InlineData("outing_page_invitee.json", false, false)]
    [InlineData("outing_page_event_visitor.json", false, true)]
    public void MemberBlock_AndShareUrl_ByRole(string file, bool member, bool share)
    {
        var page = OutingModel.Sample(file).AsObject();
        Assert.Equal(member, page.ContainsKey("member"));
        Assert.Equal(share, page.ContainsKey("shareUrl"));
        if (member) Assert.NotNull(page["member"]!["chatRoomId"]);
    }

    // UIB3-04: every member block carries expenseCount (owner and Joined members only; the block is absent for the rest).
    [Theory]
    [InlineData("outing_page_owner.json", 4)]
    [InlineData("outing_page_member.json", 0)]
    [InlineData("outing_page_completed_member.json", 2)]
    public void MemberBlock_CarriesExpenseCount(string file, int count)
        => Assert.Equal(count, (int)OutingModel.Sample(file)["member"]!["expenseCount"]!);

    [Fact]
    public void WaitingRequests_IsOwnerOnly()
    {
        Assert.Equal(2, (int)OutingModel.Sample("outing_page_owner.json")["member"]!["waitingRequests"]!);
        Assert.False(OutingModel.Sample("outing_page_member.json")["member"]!.AsObject().ContainsKey("waitingRequests"));
    }

    // goingCount = MemberCount + 1 (the owner is counted), seatsLeft = Seats - MemberCount.
    [Fact]
    public void EveryCardSample_FollowsTheSeatRule()
    {
        foreach (var file in Directory.EnumerateFiles(OutingModel.SamplesDir, "outing_*.json").Concat(Directory.EnumerateFiles(OutingModel.SamplesDir, "friends_outing_page.json")))
        {
            var card = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            if (!card.ContainsKey("seatsLeft")) continue;
            var seats = (int)card["seats"]!;
            var members = seats - (int)card["seatsLeft"]!;
            Assert.Equal(members + 1, (int)card["goingCount"]!);
            Assert.InRange(members, 0, seats);
        }
    }

    [Fact]
    public void GoingPreview_HasAtMostFiveFaces_WithoutIds()
    {
        var faces = OutingModel.Sample("outing_page_visitor.json")["goingPreview"]!.AsArray();
        Assert.InRange(faces.Count, 0, 5);
        foreach (var face in faces)
            Assert.Equal(new[] { "initial", "photoUrl" }, face!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    // ------------------------------------------------------------------------------------------------------ social me

    [Fact]
    public void SocialMe_CarriesLimitsCountsPlusEventCity_AndIsSmall()
    {
        var text = OutingModel.SampleText("social_me.json");
        var me = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(new[] { "counts", "eventCity", "faceGate", "faceStatus", "guidelinesAccepted", "limits", "photoCount", "plus", "profile", "serverNow" },
            me.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "canUpgrade", "events", "genderOnlyTrips", "groupChat", "joinRequests", "nearMe", "peopleSearch", "planState", "plans",
                "profileViews", "rides", "travelMode", "womenOnlyOpen" },
            me["limits"]!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "freeLimit", "limit", "locked", "paidLimit", "used" },
            me["limits"]!["plans"]!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "limit", "used" }, me["limits"]!["joinRequests"]!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "chatUnread", "friendRequests", "friends", "invites", "joinRequests", "joinedEvents", "joinedPlans", "joinedRides", "profileViews" },
            me["counts"]!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "isPlus", "showBadge" }, me["plus"]!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(me.ContainsKey("friendQuota"));
        Assert.False(me.ContainsKey("catalog"));
        Assert.NotNull(me["profile"]!["gender"]);
        Assert.True(me.ToJsonString().Length < 2048);
    }

    // ----------------------------------------------------------------------------------------------- join, links, views

    [Fact]
    public void JoinResults_RequestedCarriesTheRequestId_JoinedDoesNot()
    {
        var requested = OutingModel.Sample("join_result_requested.json").AsObject();
        Assert.Equal("requested", (string)requested["state"]!);
        Assert.True(requested.ContainsKey("requestId"));
        var joined = OutingModel.Sample("join_result_joined.json").AsObject();
        Assert.Equal("joined", (string)joined["state"]!);
        Assert.False(joined.ContainsKey("requestId"));
        Assert.Null(OutingModel.Sample("join_request_body.json")["note"]);
    }

    // The invite code travels only in the URL fragment.
    [Fact]
    public void InviteLink_CarriesTheCodeInTheFragment()
    {
        var url = (string)OutingModel.Sample("invite_link.json")["url"]!;
        Assert.StartsWith("https://developerbymistake.tech/go/p#", url);
        var uri = new Uri(url);
        Assert.Equal("/go/p", uri.AbsolutePath);
        Assert.Equal(string.Empty, uri.Query);
        Assert.True(uri.Fragment.Length > 20);
    }

    [Fact]
    public void BlockedCoMember_IsATravellerWithoutIdAndPhoto()
    {
        var row = OutingModel.Sample("member_row_blocked.json").AsObject();
        Assert.Equal("Traveller", (string)row["name"]!);
        Assert.False(row.ContainsKey("userId"));
        Assert.False(row.ContainsKey("photoUrl"));
    }

    [Fact]
    public void ProfileViews_FreeRowsAreTimesOnly_PlusRowsCarryThePerson()
    {
        var free = OutingModel.Sample("profile_views_free.json");
        Assert.False((bool)free["plus"]!);
        foreach (var item in free["items"]!.AsArray())
            Assert.Equal(new[] { "viewedAt" }, item!.AsObject().Select(p => p.Key).ToArray());
        var plus = OutingModel.Sample("profile_views_plus.json");
        Assert.True((bool)plus["plus"]!);
        Assert.NotNull(plus["items"]![0]!["person"]!["userId"]);
    }

    [Fact]
    public void PrivateProfileSample_IsPhotoNameAgeOnly()
    {
        var profile = OutingModel.Sample("traveller_profile_private.json").AsObject();
        Assert.True((bool)profile["privateProfile"]!);
        foreach (var hidden in new[] { "about", "interests", "skills", "level", "counters", "mutuals", "publicTrips", "homeCity" })
            Assert.False(profile.ContainsKey(hidden), hidden);
        var open = OutingModel.Sample("traveller_profile.json").AsObject();
        Assert.Equal("Dehradun", (string)open["homeCity"]!);
        foreach (var never in new[] { "level", "counters", "mutuals", "publicTrips", "relation", "completedTrips" })
            Assert.False(open.ContainsKey(never), never);
    }

    [Fact]
    public void PlanChanged_CarriesIdsOnly_AndFriendChangesHaveNoTrip()
    {
        Assert.Equal(new[] { "scope", "tripId" }, OutingModel.Sample("plan_changed.json").AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        var friends = OutingModel.Sample("plan_changed_friends.json");
        Assert.Null(friends["tripId"]);
        Assert.Equal("friendRequests", (string)friends["scope"]!);
    }

    // No sample of a person carries a phone, an email or a birth field.
    [Fact]
    public void NoSample_CarriesContactOrBirthData_ExceptTheOwnProfile()
    {
        foreach (var file in Directory.EnumerateFiles(OutingModel.SamplesDir, "*.json"))
        {
            var text = File.ReadAllText(file);
            foreach (var member in new[] { "\"phone\":", "\"phoneNumber\"", "\"mobile\"", "\"email\"", "\"contactPhone\"" })
                Assert.DoesNotContain(member, text, StringComparison.OrdinalIgnoreCase);
            if (Path.GetFileName(file) != "social_me.json") Assert.DoesNotContain("birth", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Taxi and stay on dates: kind and date words are lowercase on the wire.
    [Fact]
    public void TaxiSamples_UseLowercaseKinds_AndDates()
    {
        Assert.Equal("plan", (string)OutingModel.Sample("taxi_pickup_places_plan.json")["kind"]!);
        var ev = OutingModel.Sample("taxi_pickup_places_event.json");
        Assert.Equal("event", (string)ev["kind"]!);
        Assert.Empty(ev["drop"]!.AsArray());
        Assert.Equal((string)ev["dateFrom"]!, (string)ev["dateTo"]!);
        var create = OutingModel.Sample("taxi_create_plan_request.json");
        Assert.NotNull(create["sightseeing"]!["dates"]);
        Assert.False(create["sightseeing"]!.AsObject().ContainsKey("days"));
        var stay = OutingModel.Sample("stay_ask_request.json").AsObject();
        Assert.True(stay.ContainsKey("checkIn"));
        Assert.True(stay.ContainsKey("checkOut"));
        Assert.False(stay.ContainsKey("day"));
    }
}
