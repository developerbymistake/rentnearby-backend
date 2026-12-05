using System.Text.Json;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Join;

// Pure rules of lane BE-5: the join decision, the link decision, invite candidate states, push copy, notice routes and tabs,
// chat locks and policy, the hub grouping, and the source guards of the lane's files.
public class JoinRulesTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();

    private static OutingJoinService.SendState Public(Action<OutingJoinService.SendState>? change = null)
    {
        var s = new OutingJoinService.SendState
        {
            OwnerUserId = Owner, Visibility = OutingVisibilities.Public, JoinGender = JoinGenders.Anyone, Seats = 6, MemberCount = 0,
            State = OutingStates.Active, NotEnded = true, OwnerOk = true, MeOk = true, MyGender = SocialGenders.Male,
        };
        change?.Invoke(s);
        return s;
    }

    private static string? Error(OutingJoinService.SendState? s) => OutingJoinService.Decide(s, Me, DateTime.UtcNow).Error;

    [Fact]
    public void Public_outing_is_a_request_and_a_friends_outing_is_a_direct_join_for_a_friend()
    {
        Assert.Equal(OutingJoinService.JoinPath.Request, OutingJoinService.Decide(Public(), Me, DateTime.UtcNow).Path);
        var friends = Public(s => { s.Visibility = OutingVisibilities.Friends; s.Friend = true; });
        Assert.Equal(OutingJoinService.JoinPath.Direct, OutingJoinService.Decide(friends, Me, DateTime.UtcNow).Path);
    }

    [Fact]
    public void Not_visible_reads_the_one_404()
    {
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(null));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.Visibility = OutingVisibilities.InviteOnly)));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.Visibility = OutingVisibilities.Friends)));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.Blocked = true)));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.BlockedWithMember = true)));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.HiddenByAdminAt = DateTime.UtcNow)));
        Assert.Equal(SocialErrorTypes.TripNotFound, Error(Public(s => s.State = OutingStates.Deleted)));
    }

    [Fact]
    public void Each_refusal_has_its_type()
    {
        Assert.Equal(SocialErrorTypes.AlreadyMember, Error(Public(s => s.OwnerUserId = Me)));
        Assert.Equal(SocialErrorTypes.AlreadyMember, Error(Public(s => s.MemberStatus = TripMemberStatuses.Joined)));
        Assert.Equal(SocialErrorTypes.AlreadyMember, Error(Public(s => { s.MemberStatus = TripMemberStatuses.Invited; s.InviteLive = true; })));
        Assert.Equal(SocialErrorTypes.TripCompleted, Error(Public(s => s.NotEnded = false)));
        Assert.Equal(SocialErrorTypes.OutingReadOnly, Error(Public(s => s.LockedAt = DateTime.UtcNow)));
        Assert.Equal(SocialErrorTypes.TripGenderMismatch, Error(Public(s => s.JoinGender = JoinGenders.Women)));
        Assert.Equal(SocialErrorTypes.TripGenderMismatch, Error(Public(s => { s.JoinGender = JoinGenders.Men; s.GenderReview = true; })));
        Assert.Equal(SocialErrorTypes.CannotRejoin, Error(Public(s => s.MemberStatus = TripMemberStatuses.Removed)));
        Assert.Null(Error(Public(s => s.MemberStatus = TripMemberStatuses.Unbanned)));
        Assert.Equal(SocialErrorTypes.AlreadyRequested, Error(Public(s => s.Waiting = true)));
        Assert.Equal(SocialErrorTypes.AskAgainLater, Error(Public(s => s.DeclinedAt = DateTime.UtcNow.AddDays(-1))));
        Assert.Null(Error(Public(s => s.DeclinedAt = DateTime.UtcNow.AddDays(-31))));
        Assert.Equal(SocialErrorTypes.TripFull, Error(Public(s => s.MemberCount = 6)));
        Assert.Equal(SocialErrorTypes.TripRequestsFull, Error(Public(s => s.Pending = OutingLimits.PendingRequestsMax)));
    }

    [Fact]
    public void A_friend_already_joined_on_a_friends_outing_reads_joined_not_409()
    {
        var joined = Public(s => { s.Visibility = OutingVisibilities.Friends; s.Friend = true; s.MemberStatus = TripMemberStatuses.Joined; });
        Assert.True(OutingJoinService.FriendAlreadyJoined(joined, Me));
        Assert.False(OutingJoinService.FriendAlreadyJoined(Public(s => s.MemberStatus = TripMemberStatuses.Joined), Me));
        Assert.False(OutingJoinService.FriendAlreadyJoined(Public(s => { s.Visibility = OutingVisibilities.Friends; s.OwnerUserId = Me; s.MemberStatus = TripMemberStatuses.Joined; }), Me));
        Assert.False(OutingJoinService.FriendAlreadyJoined(Public(s => { s.Visibility = OutingVisibilities.Friends; s.Blocked = true; s.MemberStatus = TripMemberStatuses.Joined; }), Me));
        Assert.False(OutingJoinService.FriendAlreadyJoined(null, Me));
    }

    [Fact]
    public void Ask_again_answers_the_exact_time()
    {
        var declined = new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
        var d = OutingJoinService.Decide(Public(s => s.DeclinedAt = declined), Me, declined.AddDays(1));
        Assert.Equal(declined + SocialLimits.AskAgainAfter, JsonSerializer.SerializeToElement(d.Data).GetProperty("availableAt").GetDateTime());
    }

    private static OutingInviteLinkService.CodeState Code(Action<OutingInviteLinkService.CodeState>? change = null)
    {
        var s = new OutingInviteLinkService.CodeState
        {
            TripId = Guid.NewGuid(), OwnerUserId = Owner, Visibility = OutingVisibilities.InviteOnly,
            CodeLive = true, NotEnded = true, MeOk = true, State = OutingStates.Active, JoinGender = JoinGenders.Anyone, Seats = 6,
            MyGender = SocialGenders.Female,
        };
        change?.Invoke(s);
        return s;
    }

    [Fact]
    public void Link_decision_one_404_shape_and_reasons()
    {
        Assert.Equal(SocialErrorTypes.TripNotFound, OutingInviteLinkService.Decide(null, Me).Error);
        Assert.Equal(SocialErrorTypes.TripNotFound, OutingInviteLinkService.Decide(Code(s => s.CodeLive = false), Me).Error);
        Assert.Equal(SocialErrorTypes.TripNotFound, OutingInviteLinkService.Decide(Code(s => s.MyMember = TripMemberStatuses.Removed), Me).Error);
        Assert.Equal(SocialErrorTypes.TripNotFound, OutingInviteLinkService.Decide(Code(s => s.NotEnded = false), Me).Error);
        Assert.Equal(SocialErrorTypes.UseJoinRequest, OutingInviteLinkService.Decide(Code(s => s.Visibility = OutingVisibilities.Public), Me).Error);
        // SEC-13: a member already in answers joined, even when his own redeem used the last use of the code.
        Assert.True(OutingInviteLinkService.Decide(Code(s => s.MyMember = TripMemberStatuses.Joined), Me).Joined);
        Assert.True(OutingInviteLinkService.Decide(Code(s => { s.MyMember = TripMemberStatuses.Joined; s.CodeLive = false; }), Me).Joined);
        Assert.Equal(SocialErrorTypes.AlreadyMember, OutingInviteLinkService.Decide(Code(s => { s.MyMember = TripMemberStatuses.Joined; s.OwnerUserId = Me; }), Me).Error);
        Assert.Equal(SocialErrorTypes.UseJoinRequest,
            OutingInviteLinkService.Decide(Code(s => { s.MyMember = TripMemberStatuses.Joined; s.Visibility = OutingVisibilities.Public; }), Me).Error);
        Assert.Contains("tripId", JsonSerializer.Serialize(
            OutingInviteLinkService.Decide(Code(s => s.OwnerUserId = Me), Me).Data));
        Assert.Null(OutingInviteLinkService.Decide(Code(), Me).Reason);
        Assert.Equal(OutingInviteLinkService.ReasonGender, OutingInviteLinkService.Decide(Code(s => s.JoinGender = JoinGenders.Men), Me).Reason);
        Assert.Equal(OutingInviteLinkService.ReasonFull, OutingInviteLinkService.Decide(Code(s => s.MemberCount = 6), Me).Reason);
        Assert.Equal(OutingInviteLinkService.ReasonClosed, OutingInviteLinkService.Decide(Code(s => s.LockedAt = DateTime.UtcNow), Me).Reason);
        // A gender-limited outing never joins from a link: full seats do not stop a request.
        Assert.Null(OutingInviteLinkService.Decide(Code(s => { s.JoinGender = JoinGenders.Women; s.MemberCount = 6; }), Me).Reason);
    }

    [Fact]
    public void Link_url_carries_the_code_only_in_the_fragment()
    {
        var code = Guid.NewGuid();
        var url = OutingInviteLinkService.Url(null, code);
        Assert.Equal($"https://developerbymistake.tech/go/p#{code:N}", url);
        Assert.True(OutingInviteLinkService.TryCode(code.ToString("N"), out var back));
        Assert.Equal(code, back);
        Assert.False(OutingInviteLinkService.TryCode("../etc", out _));
    }

    [Fact]
    public void Invite_candidate_states()
    {
        Assert.Equal((InviteCandidateStates.Member, (string?)null), TripInviteService.CandidateState(TripMemberStatuses.Joined, false, false, false, true));
        Assert.Equal((InviteCandidateStates.Invited, (string?)null), TripInviteService.CandidateState(TripMemberStatuses.Invited, true, false, false, true));
        Assert.Equal((InviteCandidateStates.None, (string?)null), TripInviteService.CandidateState(TripMemberStatuses.Invited, false, false, false, true));
        Assert.Equal((InviteCandidateStates.Requested, (string?)null), TripInviteService.CandidateState(null, false, true, false, true));
        Assert.Equal((InviteCandidateStates.Cannot, TripInviteService.ReasonBanned), TripInviteService.CandidateState(TripMemberStatuses.Removed, false, false, false, true));
        Assert.Equal((InviteCandidateStates.Cannot, TripInviteService.ReasonGender), TripInviteService.CandidateState(null, false, false, false, false));
    }

    [Fact]
    public void Invite_lives_seven_days_never_past_the_outing_end()
    {
        var now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now.AddDays(7), TripInviteService.InviteExpiresAt(now, now.AddDays(30)));
        Assert.Equal(now.AddDays(2), TripInviteService.InviteExpiresAt(now, now.AddDays(2)));
    }

    private static List<PushSpec> PushList()
    {
        var trip = Guid.NewGuid();
        var now = DateTime.UtcNow;
        return
        [
            OutingPushCopy.JoinRequest(Owner, trip, OutingKinds.Plan, "Neha Bisht", now),
            OutingPushCopy.JoinRequestsFull(Owner, trip, OutingKinds.Event),
            OutingPushCopy.JoinAccepted(Me, Guid.NewGuid(), trip, OutingKinds.Plan, "Aman Rawat"),
            OutingPushCopy.Invite(Me, Guid.NewGuid(), 1, trip, OutingKinds.Plan, "Aman Rawat"),
            OutingPushCopy.MemberJoined(Owner, trip, Me, OutingKinds.Plan, "Neha Bisht"),
            OutingPushCopy.FriendJoined(Owner, trip, Me, OutingKinds.Plan, "Neha Bisht"),
            OutingPushCopy.LinkJoined(Owner, trip, "Neha Bisht", now),
            OutingPushCopy.Removed(Me, trip, OutingKinds.Plan, now),
            OutingPushCopy.Updated(Me, trip, OutingKinds.Event, "Aman Rawat", now),
            OutingPushCopy.Deleted(Me, trip, OutingKinds.Plan, "Aman Rawat"),
            OutingPushCopy.Hidden(Me, trip),
            OutingPushCopy.ChatMessage(Me, Guid.NewGuid(), OutingKinds.Plan, now),
        ];
    }

    public static TheoryData<PushSpecCase> Pushes()
    {
        var data = new TheoryData<PushSpecCase>();
        foreach (var p in PushList()) data.Add(new PushSpecCase(p));
        return data;
    }

    public sealed record PushSpecCase(PushSpec Spec);

    // Lock-screen rule: first name only (never the surname or username), never a title, city, date or note.
    [Theory]
    [MemberData(nameof(Pushes))]
    public void Push_copy_names_first_name_only_and_no_outing_text(PushSpecCase c)
    {
        var text = c.Spec.Title + " " + c.Spec.Body;
        Assert.DoesNotContain("Bisht", text);
        Assert.DoesNotContain("Rawat", text);
        Assert.DoesNotContain("Nainital", text);
        Assert.True(c.Spec.Key.Length <= 120);
        Assert.DoesNotContain("title", c.Spec.ArgsJson, StringComparison.OrdinalIgnoreCase);
    }

    // C-12: every push of the feature opens a LIVE route name of outing_route_names.dart (the chat room is the app-wide DM
    // room); none goes through the app's legacy redirect table (/my-trips).
    [Fact]
    public void Outing_pushes_carry_live_route_names()
    {
        var dart = Path.Combine(OutingModel.Root, "..", "Frontend", "rentnearby", "lib", "features", "outings", "outing_route_names.dart");
        Assert.SkipUnless(File.Exists(dart), "app repo not next to the backend");
        var live = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(dart), @"static const String \w+ = '([^']+)'")
            .Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains(OutingRoutes.MyOutings, live);
        Assert.Contains(OutingRoutes.Outing, live);
        Assert.Contains(OutingRoutes.Friends, live);
        Assert.Contains(OutingRoutes.FriendRequests, live);
        foreach (var p in PushList())
        {
            Assert.NotEqual("/my-trips", p.Route);
            Assert.True(live.Contains(p.Route) || p.Route == OutingRoutes.DmRoom, p.Route);
        }
        foreach (var kind in new[] { NoticeKinds.MemberRemoved, NoticeKinds.PlanDeleted, NoticeKinds.PlanHidden, NoticeKinds.JoinDeclined })
            Assert.Contains(NoticeRoutes.For(kind, Guid.NewGuid(), null).Route, live);
    }

    [Fact]
    public void Pushes_that_open_the_own_list_say_plan_or_event()
    {
        var trip = Guid.NewGuid();
        Assert.Contains("\"kind\":\"event\"", OutingPushCopy.Removed(Me, trip, OutingKinds.Event, DateTime.UtcNow).ArgsJson);
        Assert.Contains("\"kind\":\"event\"", OutingPushCopy.Deleted(Me, trip, OutingKinds.Event, "Aman").ArgsJson);
        Assert.Contains("\"kind\":\"plan\"", OutingPushCopy.Deleted(Me, trip, OutingKinds.Plan, "Aman").ArgsJson);
    }

    [Fact]
    public void Notice_row_sends_the_kind_as_a_wire_word_or_not_at_all()
    {
        var today = new DateOnly(2026, 12, 3);
        var row = new NoticeReader.TabRow { Kind = NoticeKinds.PlanDeleted, TripKind = OutingKinds.Event };
        Assert.Equal(OutingKinds.WireEvent, NoticeReader.ToRow(row, today, false).TripKind);
        row.TripKind = null;
        Assert.Null(NoticeReader.ToRow(row, today, false).TripKind);
    }

    [Fact]
    public void Join_and_chat_pushes_coalesce_inside_their_bucket()
    {
        var trip = Guid.NewGuid();
        var at = new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
        Assert.Equal(OutingPushCopy.JoinRequest(Owner, trip, OutingKinds.Plan, "A", at).Key,
            OutingPushCopy.JoinRequest(Owner, trip, OutingKinds.Plan, "B", at.AddMinutes(4)).Key);
        var room = Guid.NewGuid();
        Assert.Equal(OutingPushCopy.ChatMessage(Me, room, OutingKinds.Plan, at).Key, OutingPushCopy.ChatMessage(Me, room, OutingKinds.Plan, at.AddSeconds(50)).Key);
        Assert.NotEqual(OutingPushCopy.ChatMessage(Me, room, OutingKinds.Plan, at).Key, OutingPushCopy.ChatMessage(Me, room, OutingKinds.Plan, at.AddSeconds(61)).Key);
    }

    [Fact]
    public void Notice_tabs_map_to_kind_sets()
    {
        Assert.Equal(NoticeKinds.Requests, NoticeReader.KindsOfTab(NoticeTabs.Requests));
        Assert.Contains(NoticeKinds.JoinAccepted, NoticeReader.KindsOfTab(NoticeTabs.Plans)!);
        Assert.DoesNotContain(NoticeKinds.FriendRequest, NoticeReader.KindsOfTab(NoticeTabs.Plans)!);
        Assert.DoesNotContain(NoticeKinds.StayEditApproved, NoticeReader.KindsOfTab(NoticeTabs.All)!);
        Assert.Null(NoticeReader.KindsOfTab("unread"));
    }

    [Fact]
    public void Notice_routes_open_the_outing_and_the_friend_screens()
    {
        var trip = Guid.NewGuid();
        Assert.Equal(OutingRoutes.Outing, NoticeRoutes.For(NoticeKinds.PlanJoined, trip, null).Route);
        Assert.Equal(trip.ToString(), NoticeRoutes.For(NoticeKinds.JoinRequest, Guid.NewGuid(), trip).Args["tripId"]);
        Assert.Equal(OutingRoutes.FriendRequests, NoticeRoutes.For(NoticeKinds.FriendRequest, NoticeKinds.NoTrip, null).Route);
        Assert.Equal(OutingRoutes.MyOutings, NoticeRoutes.For(NoticeKinds.MemberRemoved, trip, null).Route);
    }

    [Fact]
    public void Neutralise_keeps_the_notice_that_tells_what_happened()
    {
        Assert.DoesNotContain(NoticeKinds.MemberRemoved, OutingNotices.GoneKinds);
        Assert.DoesNotContain(NoticeKinds.PlanDeleted, OutingNotices.GoneKinds);
        Assert.Contains(NoticeKinds.PlanUpdated, OutingNotices.GoneKinds);
        Assert.Contains(NoticeKinds.PlanInvite, OutingNotices.GoneKinds);
    }

    [Fact]
    public void Chat_policy_is_everyone_or_friends()
    {
        Assert.True(SocialChatService.PolicyAllows(MessagePolicies.Everyone, false));
        Assert.False(SocialChatService.PolicyAllows(MessagePolicies.Friends, false));
        Assert.True(SocialChatService.PolicyAllows(MessagePolicies.Friends, true));
    }

    [Fact]
    public void Read_only_beats_every_lock_but_left()
    {
        Assert.Equal(OutingChatLocks.ReadOnly, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 3, false, true, readOnly: true, ownerOnly: true));
        Assert.Equal(ChatLocks.Left, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 3, true, true, readOnly: true));
        Assert.Equal(ChatLocks.Plus, SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 3, false, false, groupChat: false, sentCount: 1));
    }

    [Fact]
    public void New_chat_limit_frees_24_hours_after_the_oldest_chat()
    {
        var now = new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
        var data = JsonSerializer.SerializeToElement(SocialChatService.NewChatLimitData(3, 3, true, now.AddHours(-20), now));
        Assert.Equal(now.AddHours(4), data.GetProperty("availableAt").GetDateTime());
        Assert.Equal(now, data.GetProperty("serverNow").GetDateTime());
        Assert.Equal(4 * 3600, data.GetProperty("retryAfterSeconds").GetInt32());
    }

    // One payload object handed to every member = one Groups call (a 51-member line is one SignalR send).
    [Fact]
    public void Hub_flush_groups_one_payload_into_one_call()
    {
        var payload = new { roomId = Guid.NewGuid() };
        var events = Enumerable.Range(0, 51).Select(_ => new SocialHubEvent(Guid.NewGuid(), SocialHubEventNames.DmMessage, payload)).ToList();
        events.Add(new SocialHubEvent(Guid.NewGuid(), SocialHubEventNames.DmUnread, new { total = 1 }));
        var batches = SocialHubEvents.Group(events);
        Assert.Equal(2, batches.Count);
        Assert.Equal(51, batches.Single(b => b.Event == SocialHubEventNames.DmMessage).Groups.Count);
    }

    // SEC-8: a caller over outing:try costs no guard or account read; the attempt is taken once (attemptTaken: true).
    [Theory]
    [InlineData("TripJoinHandlers.cs")]
    [InlineData("TripInviteLinkHandlers.cs")]
    public void Join_and_redeem_take_the_attempt_permit_before_the_guard_and_the_account_read(string file)
    {
        var text = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Api", "Handlers", "Trips", file));
        var attempt = text.IndexOf("SocialHttp.AttemptAsync(", StringComparison.Ordinal);
        Assert.True(attempt > 0);
        Assert.True(attempt < text.IndexOf("SocialSql.GuardAsync(", StringComparison.Ordinal));
        Assert.True(attempt < text.IndexOf("AccountCreatedAtAsync(db", StringComparison.Ordinal));
        Assert.Contains("attemptTaken: true", text);
    }

    // Source guards (LANES BE-5 Review-2): no follow graph, old slot counter, old hint event or calendar-month quota.
    [Theory]
    [InlineData("Follows")]
    [InlineData("HeFollowsMe")]
    [InlineData("AcceptedFollow")]
    [InlineData("TripSlots")]
    [InlineData("BuddiesChanged")]
    [InlineData("SocialMonth")]
    [InlineData("\"Buddies\"")]
    [InlineData("PlanJson")]
    public void Lane_files_never_name_removed_things(string removed)
    {
        string[][] files =
        [
            ["RentNearBy.Infrastructure", "Services", "Outings", "Join", "OutingJoinService.cs"],
            ["RentNearBy.Infrastructure", "Services", "Outings", "Invite", "OutingInviteLinkService.cs"],
            ["RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripInviteService.cs"],
            ["RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripMemberService.cs"],
            ["RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripSharingHooks.cs"],
            ["RentNearBy.Infrastructure", "Services", "Social", "SocialChatService.cs"],
            ["RentNearBy.Infrastructure", "Services", "Social", "TripGroupChat.cs"],
            ["RentNearBy.Infrastructure", "Services", "Buddy", "Be4", "NoticeReader.cs"],
            ["RentNearBy.Infrastructure", "Services", "Requests", "RequestsInboxReader.cs"],
            ["RentNearBy.Api", "Services", "BuddyLiveHints.cs"],
            ["RentNearBy.Core", "Interfaces", "Buddy", "IBuddyLiveHints.cs"],
            ["RentNearBy.Core", "Models", "Social", "SocialPushCopy.cs"],
        ];
        foreach (var parts in files)
        {
            var path = Path.Combine([OutingModel.Root, .. parts]);
            Assert.True(File.Exists(path), path);
            Assert.DoesNotContain(removed, File.ReadAllText(path), StringComparison.Ordinal);
        }
    }
}
