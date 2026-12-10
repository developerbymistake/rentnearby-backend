using System.Text.Json;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Core;

// The card and page shapes per role (privacy by type, ARCHITECTURE 5.3, 5.13): locked only for the owner, readOnly for
// everyone else, member block absent for a visitor and an invitee, the one notOpen reason, share link by visibility.
public class OutingReaderMappingTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Base = "https://developerbymistake.tech";

    private static OutingPageRow Row(string visibility = OutingVisibilities.Public, string kind = OutingKinds.Plan)
    {
        var start = IstTime.TodayIst(Now).AddDays(10);
        return new OutingPageRow
        {
            OwnerUserId = Guid.NewGuid(), Visibility = visibility, State = OutingStates.Active, TripId = Guid.NewGuid(), Kind = kind,
            JoinGender = JoinGenders.Anyone, Title = "Nainital with friends", About = "Lake walk.", CityKey = 210000001, CityName = "Nainital",
            StateName = "Uttarakhand", CityLatitude = 29.38, CityLongitude = 79.45,
            DateMode = kind == OutingKinds.Plan ? OutingDateModes.Exact : null, StartDate = start, EndDate = start.AddDays(2),
            EventAt = kind == OutingKinds.Event ? Now.AddDays(3) : null, PlaceName = kind == OutingKinds.Event ? "Tallital Boat Club" : null,
            PlaceLatitude = kind == OutingKinds.Event ? 29.3803 : null, PlaceLongitude = kind == OutingKinds.Event ? 79.4636 : null,
            Seats = 6, MemberCount = 2, EditVersion = 3, PlacesVersion = 1, CreatedAt = Now, OwnerName = "Aman Rawat",
            OwnerUsername = "aman.r", OwnerTrips = 5, OwnerBirthYear = 1999, OwnerBirthMonth = 1, LivePublic = visibility == OutingVisibilities.Public,
            NotBlocked = true, NoBlockWithMembers = true, OwnerActive = true, ViewerGender = SocialGenders.Male,
            Faces = ["Neha\u001f", "Kabir\u001fhttps://res.cloudinary.com/demo/image/upload/u/kabir.jpg"], ChatRoomId = Guid.NewGuid(), PlacesCount = 3,
            Waiting = 2,
        };
    }

    private static string Json(object o) => JsonSerializer.Serialize(o, o.GetType(), Web);

    // The stay and taxi card: owner and joined member learn "show"; only the owner learns whether one taxi can be requested.
    [Fact]
    public void Member_block_carries_the_arrange_flag()
    {
        var owner = Row();
        owner.IsOwner = true;
        var mine = OutingReader.ToPage(owner, Access(owner), Now, Base, null).Member!.Arrange!;
        Assert.True(mine.Show);
        Assert.True(mine.CanRequestTaxi);
        owner.MemberCount = 12;
        Assert.False(OutingReader.ToPage(owner, Access(owner), Now, Base, null).Member!.Arrange!.CanRequestTaxi);
        owner.TaxiRequestActive = true;
        Assert.True(OutingReader.ToPage(owner, Access(owner), Now, Base, null).Member!.Arrange!.CanRequestTaxi);

        var member = Row();
        member.IsJoined = true;
        var page = OutingReader.ToPage(member, Access(member), Now, Base, null);
        Assert.True(page.Member!.Arrange!.Show);
        Assert.Null(page.Member.Arrange.CanRequestTaxi);
        Assert.DoesNotContain("canRequestTaxi", Json(page));
        Assert.DoesNotContain("\"money\"", Json(page));
    }

    [Fact]
    public void Owner_card_has_locked_and_no_readOnly()
    {
        var r = Row();
        r.IsOwner = true;
        r.Locked = true;
        var card = OutingReader.ToCard(r, OutingMyStates.Owner, Now, OutingLockRules.ReasonOf(OwnerPlanCardStates.Free));
        Assert.True(card.Locked);
        Assert.Equal(OutingLockReasons.Plan, card.LockReason);
        Assert.Null(card.ReadOnly);
        var json = Json(card);
        Assert.DoesNotContain("readOnly", json);
    }

    // V2-SUB-10: payment off = entitled, so the card and the page say overLimit, the same word as /trips/locked.
    [Fact]
    public void Owner_lock_reason_with_payment_off_is_overLimit_on_card_and_page()
    {
        var r = Row();
        r.IsOwner = true;
        r.Locked = true;
        var reason = OutingLockRules.ReasonOf(OwnerPlanCardStates.PaymentOff);
        Assert.Equal(OutingLockReasons.OverLimit, reason);
        Assert.Equal(OutingLockReasons.OverLimit, OutingReader.ToCard(r, OutingMyStates.Owner, Now, reason).LockReason);
        Assert.Equal(OutingLockReasons.OverLimit, OutingReader.ToPage(r, Access(r), Now, Base, reason).LockReason);
        Assert.Equal(OutingLockReasons.OverLimit, OutingLockRules.Facts(SocialTestSeams.SeekerLimitsOf(10) with { PlanState = OwnerPlanCardStates.PaymentOff }).LockReason);
    }

    [Fact]
    public void Non_owner_card_has_readOnly_and_no_lock_words()
    {
        var r = Row();
        r.Locked = true;
        var card = OutingReader.ToCard(r, OutingMyStates.Member, Now, null);
        Assert.True(card.ReadOnly);
        var json = Json(card).ToLowerInvariant();
        Assert.DoesNotContain("\"locked\"", json);
        Assert.DoesNotContain("lockreason", json);
        Assert.DoesNotContain("subscri", json);
    }

    [Fact]
    public void Card_counts_and_when_shapes()
    {
        var card = OutingReader.ToCard(Row(), OutingMyStates.None, Now, null);
        Assert.Equal(4, card.SeatsLeft);
        Assert.Equal(3, card.GoingCount);
        Assert.Equal(OutingDateModes.WireExact, card.When.Mode);
        Assert.Equal("public", card.Visibility);
        Assert.Null(card.Owner.Username);
        var ev = OutingReader.ToCard(Row(kind: OutingKinds.Event), OutingMyStates.None, Now, null);
        Assert.Equal(OutingDateModes.WireAt, ev.When.Mode);
        Assert.Equal("Tallital Boat Club", ev.PlaceName);
        var rough = Row();
        rough.DateMode = OutingDateModes.Rough;
        rough.WindowMonths = 2;
        rough.WindowUntil = IstTime.TodayIst(Now).AddMonths(2);
        Assert.Equal(OutingDateModes.WireRough, OutingReader.ToCard(rough, OutingMyStates.None, Now, null).When.Mode);
    }

    [Fact]
    public void Username_only_for_a_friend_of_the_owner()
    {
        var r = Row();
        r.FriendOfOwner = true;
        Assert.Equal("aman.r", OutingReader.ToCard(r, OutingMyStates.None, Now, null).Owner.Username);
    }

    private static OutingAccess Access(OutingPageRow r) => OutingAccessGate.Decide(r.Facts());

    [Fact]
    public void Visitor_page_has_no_member_block_and_can_request_a_public_outing()
    {
        var r = Row();
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Null(page.Member);
        Assert.Equal(OutingViewerRoles.Visitor, page.Viewer.Role);
        Assert.True(page.Viewer.CanRequest);
        Assert.False(page.Viewer.CanJoin);
        Assert.Equal($"{Base}/go/o/{r.TripId}", page.ShareUrl);
        Assert.Equal(3, page.GoingPreview.Count);
        Assert.Equal("A", page.GoingPreview[0].Initial);
        Assert.Null(page.GoingPreview[1].PhotoUrl);
        Assert.DoesNotContain("\"member\"", Json(page));
    }

    [Fact]
    public void Friend_of_the_owner_on_a_friends_outing_joins_with_one_tap()
    {
        var r = Row(OutingVisibilities.Friends);
        r.FriendOfOwner = true;
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.True(page.Viewer.CanJoin);
        Assert.False(page.Viewer.CanRequest);
        Assert.Equal("friends", page.Visibility);
        Assert.NotNull(page.ShareUrl);
    }

    [Fact]
    public void Owner_page_has_the_member_block_with_waiting_requests()
    {
        var r = Row(OutingVisibilities.InviteOnly);
        r.IsOwner = true;
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Equal(OutingMyStates.Owner, page.MyState);
        Assert.Equal(2, page.Member!.WaitingRequests);
        Assert.Equal(3, page.Member.PlacesCount);
        Assert.Null(page.ShareUrl);
    }

    [Fact]
    public void Member_page_has_no_waiting_requests_and_the_chat_room()
    {
        var r = Row();
        r.IsJoined = true;
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Equal(OutingMyStates.Member, page.MyState);
        Assert.Null(page.Member!.WaitingRequests);
        Assert.Equal(r.ChatRoomId, page.Member.ChatRoomId);
    }

    // UIB3-04: the member block carries the expense count (frame 16 "No expenses yet." needs no second read); a visitor never sees it.
    [Fact]
    public void Member_block_carries_expenseCount_for_owner_and_member_only()
    {
        var owner = Row();
        owner.IsOwner = true;
        owner.ExpenseCount = 4;
        Assert.Equal(4, OutingReader.ToPage(owner, Access(owner), Now, Base, null).Member!.ExpenseCount);

        var member = Row();
        member.IsJoined = true;
        var page = OutingReader.ToPage(member, Access(member), Now, Base, null);
        Assert.Equal(0, page.Member!.ExpenseCount);
        Assert.Contains("\"expenseCount\":0", Json(page));

        var visitor = Row();
        visitor.ExpenseCount = 4;
        Assert.DoesNotContain("expenseCount", Json(OutingReader.ToPage(visitor, Access(visitor), Now, Base, null)));
    }

    [Fact]
    public void Invitee_page_carries_the_invite_member_id_and_no_member_block()
    {
        var r = Row(OutingVisibilities.InviteOnly);
        r.IsInvitee = true;
        r.InviteMemberId = Guid.NewGuid();
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Equal(OutingMyStates.Invited, page.MyState);
        Assert.Equal(r.InviteMemberId, page.Viewer.InviteMemberId);
        Assert.Null(page.Member);
    }

    [Fact]
    public void Event_page_point_is_the_pin_and_place_line_is_set()
    {
        var r = Row(kind: OutingKinds.Event);
        r.MeetName = "Boat Club gate";
        r.MeetLandmark = "Near the temple";
        r.MeetLatitude = 29.3911;
        r.MeetLongitude = 79.4622;
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Equal(29.3911, page.Point.Latitude);
        Assert.Equal("Boat Club gate", page.Meet!.Name);
        Assert.Null(page.MeetName);
        Assert.Equal("Tallital Boat Club", page.Place!.Name);
    }

    [Fact]
    public void Not_open_reasons_in_order()
    {
        var r = Row();
        r.MemberCount = 6;
        Assert.Equal(OutingNotOpenReasons.Full, OutingReader.NotOpenReason(r, Now, out _));
        r = Row();
        r.JoinGender = JoinGenders.Women;
        Assert.Equal(OutingNotOpenReasons.Gender, OutingReader.NotOpenReason(r, Now, out _));
        r = Row();
        r.Banned = true;
        Assert.Equal(OutingNotOpenReasons.CannotRejoin, OutingReader.NotOpenReason(r, Now, out _));
        r = Row();
        r.RequestsFull = true;
        Assert.Equal(OutingNotOpenReasons.RequestsFull, OutingReader.NotOpenReason(r, Now, out _));
        r = Row();
        r.MyDeclinedAt = Now.AddDays(-3);
        Assert.Equal(OutingNotOpenReasons.AskAgainLater, OutingReader.NotOpenReason(r, Now, out var at));
        Assert.Equal(Now.AddDays(-3) + SocialLimits.AskAgainAfter, at);
        r = Row();
        r.Locked = true;
        Assert.Equal(OutingNotOpenReasons.Closed, OutingReader.NotOpenReason(r, Now, out _));
        Assert.Null(OutingReader.NotOpenReason(Row(), Now, out _));
    }

    [Fact]
    public void A_waiting_request_shows_requested_and_cancel()
    {
        var r = Row();
        r.MyRequestId = Guid.NewGuid();
        var page = OutingReader.ToPage(r, Access(r), Now, Base, null);
        Assert.Equal(OutingMyStates.Requested, page.MyState);
        Assert.True(page.Viewer.CanCancelRequest);
        Assert.Equal(r.MyRequestId, page.Viewer.RequestId);
    }

    [Fact]
    public void Gender_under_review_counts_as_unknown()
    {
        var r = Row();
        r.JoinGender = JoinGenders.Men;
        r.ViewerUnderReview = true;
        Assert.Equal(OutingNotOpenReasons.Gender, OutingReader.NotOpenReason(r, Now, out _));
    }
}
