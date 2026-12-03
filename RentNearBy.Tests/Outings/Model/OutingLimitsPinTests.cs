using System.Text.Json.Nodes;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// Every number of the feature, pinned. A change here is a contract change: the app mirrors these in OutingRules (Dart).
public class OutingLimitsPinTests
{
    [Fact]
    public void OutingLimits_AreTheContractValues()
    {
        Assert.Equal(1, OutingLimits.SeatsMin);
        Assert.Equal(50, OutingLimits.SeatsMax);
        Assert.Equal(3, OutingLimits.TitleMin);
        Assert.Equal(60, OutingLimits.TitleMax);
        Assert.Equal(500, OutingLimits.AboutMax);
        Assert.Equal(200, OutingLimits.NoteMax);
        Assert.Equal(5, OutingLimits.MaxNights);
        Assert.Equal(6, OutingLimits.MaxDayNumber);
        Assert.Equal(1, OutingLimits.WindowMonthsMin);
        Assert.Equal(6, OutingLimits.WindowMonthsMax);
        Assert.Equal(2, OutingLimits.WindowMonthsDefault);
        Assert.Equal(365, OutingLimits.ExactStartAheadDays);
        Assert.Equal(15, OutingLimits.EventMinLeadMinutes);
        Assert.Equal(180, OutingLimits.EventAheadDays);
        Assert.Equal(60, OutingLimits.MaxPlaces);
        Assert.Equal(12, OutingLimits.PartyMax);
        Assert.Equal(11, OutingLimits.ChildrenMax);
        Assert.Equal(50, OutingLimits.PendingRequestsMax);
        Assert.Equal(30, OutingLimits.DeletedKeepDays);
        Assert.Equal(6, OutingLimits.CreatesPerDay);
        Assert.Equal(24, OutingLimits.NewAccountHours);
        Assert.Equal(72, OutingLimits.ReturningAccountHours);
        Assert.Equal(150, OutingLimits.PlansNearKm);
        Assert.Equal(50, OutingLimits.EventsNearKm);
        Assert.Equal(7, OutingLimits.InviteLinkDays);
        Assert.Equal(30, OutingLimits.InvitesPerDay);
        Assert.Equal(20, OutingLimits.ReportsPerDay);
        Assert.Equal(48, OutingLimits.ChatAfterEndHours);
        Assert.Equal(6, OutingLimits.EventCityChangeHours);
        Assert.Equal(30, OutingLimits.ProfileViewKeepDays);
        Assert.Equal(5, OutingLimits.ConnectionsPerUser);
        Assert.Equal(16 * 1024, OutingLimits.RequestBodyMaxBytes);
        Assert.Equal(30, OutingLimits.PlaceRefMinutes);
        Assert.Equal(5, OutingLimits.GoingPreviewMax);
        Assert.Equal(50, OutingLimits.LockedListMax);
        Assert.Equal(50, OutingLimits.PageMax);
        Assert.Equal(30, OutingLimits.PeoplePage);
        Assert.Equal(5, OutingLimits.CachedFeedPages);
        Assert.Equal(10, OutingLimits.FeedbackMin);
        Assert.Equal(2000, OutingLimits.FeedbackMax);
        Assert.Equal(5, OutingLimits.FeedbackPerDay);
        Assert.Equal(180, OutingLimits.FeedbackKeepDays);
        Assert.Equal(1000, OutingLimits.DeletedAccountBlockersMax);
        Assert.Equal(5, OutingLimits.AdminMaxFailedLogins);
        Assert.Equal(15, OutingLimits.AdminLockMinutes);
        Assert.Equal(1, OutingLimits.NewAccountPublicOutings);
        Assert.Equal(3, OutingLimits.NewAccountFriendRequests);
    }

    // Explore, What's Happening and the people lists (EXPLORE_ARCH 4.8).
    [Fact]
    public void ExploreLimits_AreTheContractValues()
    {
        Assert.Equal(4, OutingLimits.PeopleFreeVisible);
        Assert.Equal(5, OutingLimits.ExploreFreeVisible);
        Assert.Equal(6, OutingLimits.PeopleLockedShowMax);
        Assert.Equal(60, OutingLimits.PeoplePageMax);
        Assert.Equal(7, OutingLimits.PeopleNearDays);
        Assert.Equal(3, OutingLimits.PeopleNearLockedMax);
        Assert.Equal(10, OutingLimits.RailMax);
        Assert.Equal(1, OutingLimits.RecommendedMin);
        Assert.Equal(30, OutingLimits.PopularPageMax);
        Assert.Equal(300, OutingLimits.ProfileOpensPerDay);
        Assert.Equal(200, OutingLimits.RecommendedPoolMax);
        Assert.Equal(500, OutingLimits.RecommendedCandidatesMax);
        Assert.Equal(50, OutingLimits.RecommendedFriendsMax);
        Assert.Equal(40, OutingLimits.RecommendedFriendsOfFriendMax);
        Assert.Equal(50, OutingLimits.RecommendedOutingPeopleMax);
        Assert.Equal(30, OutingLimits.DestinationsDefault);
        Assert.Equal(50, OutingLimits.DestinationsMax);
        Assert.Equal(40, OutingLimits.PeopleGoingSourceOutings);
        Assert.Equal(18, OutingLimits.PeopleAgeMin);
        Assert.Equal(99, OutingLimits.PeopleAgeMax);
        Assert.Equal(300, OutingLimits.PeopleNearPoolMax);
        Assert.Equal(20, OutingLimits.PeopleNearPageDefault);
        Assert.Equal(30, OutingLimits.PeopleNearPageMax);
        Assert.Equal(5, OutingLimits.PeopleNearCachedPages);
        Assert.Equal(366, OutingLimits.SearchSpanDaysMax);
        Assert.Equal(1, OutingLimits.SearchPastDays);
        Assert.True(OutingLimits.PeopleFreeVisible + OutingLimits.PeopleLockedShowMax <= OutingLimits.PeoplePageMax);
        Assert.True(OutingLimits.RecommendedMin <= OutingLimits.RecommendedHomeMax);
        Assert.Equal(5, OutingLimits.RecommendedHomeMax);
        Assert.True(OutingLimits.ExploreFreeVisible < OutingLimits.RailMax);
    }

    [Fact]
    public void PlusFeatures_AreTheSixWireFeatures()
    {
        Assert.Equal(new[] { "womenOnly", "nearMe", "travelMode", "profileViews", "groupChat", "peopleSearch" }, PlusFeatures.All.ToArray());
        Assert.Equal("peopleSearch", PlusFeatures.PeopleSearch);
    }

    [Fact]
    public void ListWords_AreTheWireValues()
    {
        Assert.Equal("all", FeedKinds.WireAll);
        Assert.Equal(new[] { "new", "start", "popular" }, FeedSorts.All.ToArray());
        Assert.Equal(new[] { "n", "s", "p" }, FeedSorts.All.Select(FeedSorts.Letter).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => FeedSorts.Letter("title"));
        Assert.Equal(new[] { "active", "distance" }, PeopleSorts.All.ToArray());
        Assert.Equal(new[] { "today", "week", "month" }, PeopleActiveFilters.All.ToArray());
        Assert.Equal(new int?[] { 0, 7, 30 }, PeopleActiveFilters.All.Select(PeopleActiveFilters.Days).ToArray());
        Assert.Null(PeopleActiveFilters.Days("year"));
        Assert.Null(PeopleActiveFilters.Days(null));
        Assert.Equal(new[] { "M", "F" }, PeopleGenders.All.ToArray());
        Assert.Equal(new[] { "open", "locked" }, NearPeopleStates.All.ToArray());
    }

    // ONE people counter for /trips/people and /trips/people/near, one key per user per minute; the profile day key per IST day.
    [Fact]
    public void PeopleCounter_AndProfileDayKey()
    {
        var user = Guid.NewGuid();
        var t = Dates.Utc(2026, 12, 2, 6, 15, 10);
        Assert.Equal(30, OutingRateLimits.PeopleReadsPerMinute);
        Assert.Equal($"outing:ppl:{user}:{OutingRateLimits.MinuteBucket(t)}", OutingRateLimits.PeopleWindowKey(user, t));
        Assert.Equal(OutingRateLimits.PeopleWindowKey(user, t), OutingRateLimits.PeopleWindowKey(user, t.AddSeconds(49)));
        Assert.NotEqual(OutingRateLimits.PeopleWindowKey(user, t), OutingRateLimits.PeopleWindowKey(user, t.AddSeconds(50)));
        Assert.NotEqual(OutingRateLimits.PeopleWindowKey(user, t), OutingRateLimits.FeedWindowKey(user, t));
        Assert.Equal($"profile:day:{user}:20261202", OutingRateLimits.ProfileDayKey(user, new DateOnly(2026, 12, 2)));
        Assert.NotEqual(OutingRateLimits.ProfileDayKey(user, new DateOnly(2026, 12, 2)), OutingRateLimits.ProfileDayKey(user, new DateOnly(2026, 12, 3)));
        Assert.Equal(TimeSpan.FromHours(26), OutingRateLimits.ProfileDayTtl);
        Assert.Equal(60, OutingRateLimits.FeedReadsPerMinute);
    }

    [Fact]
    public void FriendLimits_AreTheContractValues()
    {
        Assert.Equal(500, FriendLimits.MaxFriends);
        Assert.Equal(20, FriendLimits.MaxWaitingSent);
        Assert.Equal(100, FriendLimits.MaxPendingReceived);
        Assert.Equal(5, FriendLimits.RequestPushesPerHour);
        Assert.Equal(72, FriendLimits.AutoHoldProvisionalHours);
        Assert.Equal(7, FriendLimits.AutoHoldReporterMinAgeDays);
        Assert.Equal(TimeSpan.FromHours(72), FriendLimits.AutoHoldFor);
        Assert.Equal(TimeSpan.FromDays(14), FriendLimits.RequestExpiry);
        Assert.Equal(TimeSpan.FromDays(30), FriendLimits.ResendCooldown);
        Assert.Equal(TimeSpan.FromHours(24), FriendLimits.DailyWindow);
        Assert.Equal(3, FriendLimits.AutoHoldReports);
        Assert.Equal(3, FriendLimits.AutoHoldReporters);
        Assert.Equal(1000, FriendLimits.MaxBlocks);
    }

    // The party cap of taxi and stay stays 12; membership is capped only by Seats; an expense may be shared by everyone.
    [Fact]
    public void SharingCaps_FollowTheSeats()
    {
        Assert.Equal(12, BuddyLimits.MaxTravellers);
        Assert.Equal(50, BuddyLimits.MaxViewers);
        Assert.Equal(50, BuddyLimits.InviteIdsMax);
        Assert.Equal(51, BuddyLimits.MaxSharers);
        Assert.Equal(30, BuddyLimits.InvitesPerDay);
        Assert.Equal(200, SocialLimits.JoinNoteMax);
        Assert.Equal(50, SocialLimits.PendingRequestsMax);
    }

    [Fact]
    public void RateLimits_AreTheContractValues()
    {
        var user = Guid.NewGuid();
        var trip = Guid.NewGuid();
        Assert.Equal(30, OutingRateLimits.Attempt(user).Max);
        Assert.Equal(TimeSpan.FromMinutes(1), OutingRateLimits.Attempt(user).Window);
        Assert.Equal($"outing:try:{user}", OutingRateLimits.Attempt(user).Key);
        Assert.Equal(30, OutingRateLimits.JoinGate(trip).Max);
        Assert.Equal(TimeSpan.FromSeconds(10), OutingRateLimits.JoinGate(trip).Window);
        Assert.Equal($"outing:join:{trip}", OutingRateLimits.JoinGate(trip).Key);
        Assert.Equal(30, OutingRateLimits.RedeemGate(trip).Max);
        Assert.Equal(60, OutingRateLimits.DmRead(user).Max);
        Assert.Equal(12, OutingRateLimits.TripRoomSend(user, trip).Max);
        Assert.Equal(120, OutingRateLimits.TripRoomFlood(trip).Max);
        Assert.Equal(5, OutingRateLimits.Feedback(user).Max);
        Assert.Equal(TimeSpan.FromHours(24), OutingRateLimits.Feedback(user).Window);
        Assert.Equal(30, OutingRateLimits.Invite(user).Max);
        Assert.Equal(120, OutingRateLimits.ReadsPerMinute);
    }

    [Fact]
    public void ReadCounter_IsOneKeyPerUserPerMinute()
    {
        var user = Guid.NewGuid();
        var t = Dates.Utc(2026, 12, 2, 6, 15, 10);
        Assert.Equal(OutingRateLimits.ReadWindowKey(user, t), OutingRateLimits.ReadWindowKey(user, t.AddSeconds(49)));
        Assert.NotEqual(OutingRateLimits.ReadWindowKey(user, t), OutingRateLimits.ReadWindowKey(user, t.AddSeconds(50)));
        Assert.NotEqual(OutingRateLimits.ReadWindowKey(user, t), OutingRateLimits.ReadWindowKey(Guid.NewGuid(), t));
    }

    // Per-IP keys only for an account under 24 hours (carrier NAT); IPv6 by its /64.
    [Fact]
    public void IpKey_OnlyForNewAccounts_AndByNetworkForIpv6()
    {
        var now = Dates.Utc(2026, 12, 2);
        Assert.True(OutingRateLimits.UsesIpKey(now.AddHours(-23), now));
        Assert.False(OutingRateLimits.UsesIpKey(now.AddHours(-24), now));
        Assert.Equal("203.0.113.9", OutingRateLimits.IpKey("203.0.113.9"));
        Assert.Equal("203.0.113.9", OutingRateLimits.IpKey("::ffff:203.0.113.9"));
        Assert.Equal(OutingRateLimits.IpKey("2401:4900:1c5a:9f00:1:2:3:4"), OutingRateLimits.IpKey("2401:4900:1c5a:9f00:ffff:eeee:dddd:cccc"));
        Assert.NotEqual(OutingRateLimits.IpKey("2401:4900:1c5a:9f00::1"), OutingRateLimits.IpKey("2401:4900:1c5a:9f01::1"));
        Assert.EndsWith("/64", OutingRateLimits.IpKey("2401:4900:1c5a:9f00::1"));
        Assert.Equal("unknown", OutingRateLimits.IpKey("not an ip"));
    }

    [Fact]
    public void PushKeys_CoalesceInsideTheirBucket_AndFitTheOutboxColumn()
    {
        var trip = Guid.NewGuid();
        var user = Guid.NewGuid();
        var t = Dates.Utc(2026, 12, 2, 6, 0, 0);
        Assert.Equal(OutingPushKeys.Chat(trip, user, t), OutingPushKeys.Chat(trip, user, t.AddSeconds(59)));
        Assert.NotEqual(OutingPushKeys.Chat(trip, user, t), OutingPushKeys.Chat(trip, user, t.AddSeconds(60)));
        Assert.Equal(OutingPushKeys.Join(trip, user, t), OutingPushKeys.Join(trip, user, t.AddSeconds(299)));
        Assert.NotEqual(OutingPushKeys.Join(trip, user, t), OutingPushKeys.Join(trip, user, t.AddSeconds(300)));
        Assert.Equal(OutingPushKeys.Updated(trip, user, t), OutingPushKeys.Updated(trip, user, t.AddSeconds(899)));
        Assert.NotEqual(OutingPushKeys.Updated(trip, user, t), OutingPushKeys.Updated(trip, user, t.AddSeconds(900)));
        var friendKeys = Enumerable.Range(0, 60).Select(m => OutingPushKeys.FriendRequest(user, t.AddMinutes(m))).Distinct().Count();
        Assert.Equal(FriendLimits.RequestPushesPerHour, friendKeys);
        foreach (var key in new[]
                 {
                     OutingPushKeys.Chat(trip, user, t), OutingPushKeys.Join(trip, user, t), OutingPushKeys.Updated(trip, user, t),
                     OutingPushKeys.FriendRequest(user, t), OutingPushKeys.LinkJoined(trip, user, t), OutingPushKeys.Removed(trip, user, t),
                     OutingPushKeys.MemberJoined(trip, user), OutingPushKeys.Deleted(trip, user), OutingPushKeys.Hidden(trip, user),
                     OutingPushKeys.Invite(trip, int.MaxValue), OutingPushKeys.ProfileViews(user, new DateOnly(2026, 12, 2)),
                 })
            Assert.True(key.Length <= 120, key);
    }

    [Fact]
    public void MassPushes_AreSpreadOver15Minutes()
    {
        var now = Dates.Utc(2026, 12, 2, 1, 30);
        Assert.Equal(now, OutingPushKeys.Paced(now, 0, 1000));
        Assert.Equal(now.AddMinutes(7.5), OutingPushKeys.Paced(now, 500, 1000));
        Assert.True(OutingPushKeys.Paced(now, 999, 1000) < now.AddMinutes(15));
        Assert.Equal(now, OutingPushKeys.Paced(now, 0, 1));
    }

    // contract_samples/outing_rules.json is what the app copies: every value in it equals the Backend constant.
    [Fact]
    public void OutingRulesSample_EqualsTheBackendConstants()
    {
        var s = OutingModel.Sample("outing_rules.json");
        var expected = new Dictionary<string, int>
        {
            ["seatsMin"] = OutingLimits.SeatsMin, ["seatsMax"] = OutingLimits.SeatsMax, ["titleMin"] = OutingLimits.TitleMin,
            ["titleMax"] = OutingLimits.TitleMax, ["aboutMax"] = OutingLimits.AboutMax, ["noteMax"] = OutingLimits.NoteMax,
            ["maxNights"] = OutingLimits.MaxNights, ["windowMonthsMin"] = OutingLimits.WindowMonthsMin,
            ["windowMonthsMax"] = OutingLimits.WindowMonthsMax, ["windowMonthsDefault"] = OutingLimits.WindowMonthsDefault,
            ["exactStartAheadDays"] = OutingLimits.ExactStartAheadDays, ["eventMinLeadMinutes"] = OutingLimits.EventMinLeadMinutes,
            ["eventAheadDays"] = OutingLimits.EventAheadDays, ["maxPlaces"] = OutingLimits.MaxPlaces, ["partyMax"] = OutingLimits.PartyMax,
            ["adultsMin"] = OutingLimits.AdultsMin, ["pendingRequestsMax"] = OutingLimits.PendingRequestsMax,
            ["createsPerDay"] = OutingLimits.CreatesPerDay, ["inviteLinkDays"] = OutingLimits.InviteLinkDays,
            ["invitesPerDay"] = OutingLimits.InvitesPerDay, ["chatAfterEndHours"] = OutingLimits.ChatAfterEndHours,
            ["eventCityChangeHours"] = OutingLimits.EventCityChangeHours, ["profileViewKeepDays"] = OutingLimits.ProfileViewKeepDays,
            ["plansNearKm"] = OutingLimits.PlansNearKm, ["eventsNearKm"] = OutingLimits.EventsNearKm,
            ["goingPreviewMax"] = OutingLimits.GoingPreviewMax, ["pageMax"] = OutingLimits.PageMax,
            ["feedbackMin"] = OutingLimits.FeedbackMin, ["feedbackMax"] = OutingLimits.FeedbackMax,
            ["feedbackPerDay"] = OutingLimits.FeedbackPerDay, ["maxFriends"] = FriendLimits.MaxFriends,
            ["maxWaitingSent"] = FriendLimits.MaxWaitingSent, ["maxPendingReceived"] = FriendLimits.MaxPendingReceived,
        };
        foreach (var (key, value) in expected)
            Assert.Equal(value, (int)s[key]!);
        var numbers = s.AsObject().Where(p => p.Value is JsonValue).Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal);
        Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(), numbers.ToArray());

        Assert.Equal(new[] { OutingKinds.WirePlan, OutingKinds.WireEvent }, Strings(s["kinds"]));
        Assert.Equal(new[] { OutingVisibilities.WirePublic, OutingVisibilities.WireFriends, OutingVisibilities.WirePrivate }, Strings(s["visibilities"]));
        Assert.Equal(JoinGenders.All.ToArray(), Strings(s["joinGenders"]));
        Assert.Equal(new[] { OutingDateModes.WireExact, OutingDateModes.WireRough }, Strings(s["dateModes"]));
        Assert.Equal(MessagePolicies.All.ToArray(), Strings(s["messagePolicies"]));
        Assert.Equal(OutingLive.Scopes.ToArray(), Strings(s["liveScopes"]));
        Assert.Equal(PlusFeatures.All.ToArray(), Strings(s["plusFeatures"]));

        var keys = s["seekerKeys"]!.AsObject();
        Assert.Equal(SeekerPlanKeys.All.OrderBy(k => k, StringComparer.Ordinal).ToArray(), keys.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        foreach (var key in SeekerPlanKeys.All)
        {
            Assert.Equal(SeekerPlanKeys.FreeDefault(key), (int)keys[key]!["free"]!);
            Assert.Equal(SeekerPlanKeys.PlusDefault(key), (int)keys[key]!["plus"]!);
        }
        Assert.Equal(SeekerPlanSeed.Price1m, (int)s["seekerPlus"]!["priceInr"]!);
        Assert.Equal(SeekerPlanSeed.CycleMonths, (int)s["seekerPlus"]!["cycleMonths"]!);
        Assert.Equal(SeekerPlanSeed.PlayProductId, (string)s["seekerPlus"]!["playProductId"]!);
        Assert.Equal(SeekerPlanSeed.PlayBasePlanId, (string)s["seekerPlus"]!["playBasePlanId"]!);
    }

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(n => (string)n!).ToArray();
}
