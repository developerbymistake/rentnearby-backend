using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using Row = RentNearBy.Infrastructure.Services.Outings.OutingFeedReader.OverlayRow;

namespace RentNearBy.Tests.Outings.Feed;

// A feed card as a non-owner sees it: seat rule, readOnly false and no lock fields, myState in priority order, when by kind.
public class FeedCardTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = IstTime.TodayIst(Now);

    private static Row Plan(Action<Row>? change = null)
    {
        var r = new Row
        {
            TripId = Guid.NewGuid(), Kind = OutingKinds.Plan, Title = "Nainital with friends", CityKey = 210000001, CityName = "Nainital",
            StateName = "Uttarakhand", DateMode = OutingDateModes.Exact, StartDate = Today.AddDays(10), EndDate = Today.AddDays(12),
            Seats = 6, MemberCount = 2, JoinGender = JoinGenders.Anyone, State = OutingStates.Active, CreatedAt = Now.AddHours(-1),
            OwnerId = Guid.NewGuid(), OwnerName = "aman Rawat", OwnerTrips = 3, OwnerHomeCity = "Dehradun", OwnerBirthYear = 1999,
            OwnerBirthMonth = 5, OwnerLastActive = Today, OwnerPlus = true, Visibility = OutingVisibilities.Public,
        };
        change?.Invoke(r);
        return r;
    }

    private static Row Viewer(string? gender = SocialGenders.Male, bool review = false)
        => new() { ViewerId = Guid.NewGuid(), ViewerGender = gender, ViewerReviewAt = review ? Now : null };

    [Theory]
    [InlineData("https://res.cloudinary.com/x/image/upload/a.jpg", true)]
    [InlineData("https://cloudinary.com/a.jpg", true)]
    [InlineData("http://res.cloudinary.com/x/image/upload/a.jpg", false)]
    [InlineData("https://evilcloudinary.com/a.jpg", false)]
    [InlineData("https://res.cloudinary.com.example.org/a.jpg", false)]
    [InlineData("https://upload.wikimedia.org/a.jpg", false)]
    [InlineData("v1/a.jpg", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_cover_is_only_a_photo_of_our_own_image_host(string? url, bool sent)
        => Assert.Equal(sent ? url : null, OutingFeedReader.OwnPhoto(url));

    [Fact]
    public void The_overlay_reads_the_spots_own_photo_only_in_the_same_statement()
    {
        Assert.Contains("FROM \"TripPlaces\" p WHERE p.\"TripId\" = t.\"Id\"", OutingFeedReader.OverlaySql);
        Assert.Contains("AND t.\"PlaceRef\" = 'spot:' || p.\"SpotId\" LIMIT 1) AS \"PlaceImage\"", OutingFeedReader.OverlaySql);
        Assert.DoesNotContain("p.\"Position\"", OutingFeedReader.OverlaySql);
    }

    [Theory]
    [InlineData("P", "public")]
    [InlineData("F", "friends")]
    [InlineData("I", "private")]
    [InlineData(null, "private")]
    public void A_card_says_the_real_visibility_of_its_row(string? stored, string wire)
        => Assert.Equal(wire, OutingFeedReader.Card(Plan(r => r.Visibility = stored), Viewer(), true, Now, Today).Visibility);

    [Fact]
    public void Card_seat_rule_and_non_owner_fields()
    {
        var card = OutingFeedReader.Card(Plan(), Viewer(), paymentOn: true, Now, Today);
        Assert.Equal(6, card.Seats);
        Assert.Equal(4, card.SeatsLeft);
        Assert.Equal(3, card.GoingCount);
        Assert.Equal(OutingVisibilities.WirePublic, card.Visibility);
        Assert.Equal(OutingKinds.WirePlan, card.Kind);
        Assert.False(card.ReadOnly);
        Assert.Null(card.Locked);
        Assert.Null(card.LockReason);
        Assert.Null(card.PlaceName);
        Assert.Equal(OutingWireStatuses.Upcoming, card.Status);
        Assert.Equal(DateTimeKind.Utc, card.CreatedAt.Kind);
    }

    [Fact]
    public void Owner_block_has_level_age_initial_active_line_and_no_username()
    {
        var owner = OutingFeedReader.Card(Plan(), Viewer(), true, Now, Today).Owner;
        Assert.Equal("A", owner.Initial);
        Assert.Equal(TravelLevels.Level(3), owner.Level);
        Assert.Equal(OutingClock.Age(1999, 5, Today), owner.Age);
        Assert.Equal(OutingClock.ActiveToday, owner.ActiveLine);
        Assert.True(owner.Plus);
        Assert.Null(owner.Username);
    }

    [Fact]
    public void No_plus_badge_while_payment_is_off_or_the_owner_hides_it()
    {
        Assert.False(OutingFeedReader.Card(Plan(), Viewer(), paymentOn: false, Now, Today).Owner.Plus);
        Assert.False(OutingFeedReader.Card(Plan(r => r.OwnerPlus = false), Viewer(), true, Now, Today).Owner.Plus);
    }

    [Fact]
    public void Seats_left_never_negative()
        => Assert.Equal(0, OutingFeedReader.Card(Plan(r => r.MemberCount = 9), Viewer(), true, Now, Today).SeatsLeft);

    [Fact]
    public void When_by_kind()
    {
        Assert.Equal(OutingDateModes.WireExact, OutingFeedReader.When(Plan()).Mode);
        var rough = OutingFeedReader.When(Plan(r => { r.DateMode = OutingDateModes.Rough; r.WindowMonths = 2; r.WindowUntil = Today.AddMonths(2); }));
        Assert.Equal(OutingDateModes.WireRough, rough.Mode);
        Assert.Equal(2, rough.Months);
        Assert.Null(rough.StartDate);
        var at = Now.AddDays(3);
        var ev = OutingFeedReader.When(Plan(r => { r.Kind = OutingKinds.Event; r.DateMode = null; r.EventAt = at; }));
        Assert.Equal(OutingDateModes.WireAt, ev.Mode);
        Assert.Equal(at, ev.EventAt);
    }

    [Fact]
    public void Event_card_shows_the_place()
        => Assert.Equal("Boat Club", OutingFeedReader.Card(Plan(r => { r.Kind = OutingKinds.Event; r.PlaceName = "Boat Club"; r.EventAt = Now.AddDays(1); }),
            Viewer(), true, Now, Today).PlaceName);

    [Fact]
    public void My_state_member_beats_invited_beats_requested()
    {
        Assert.Equal(OutingMyStates.Member, OutingFeedReader.MyState(Plan(r => { r.MyMember = TripMemberStatuses.Joined; r.MyRequest = JoinRequestStatuses.Waiting; }), Viewer(), Now));
        Assert.Equal(OutingMyStates.Invited, OutingFeedReader.MyState(Plan(r => { r.MyMember = TripMemberStatuses.Invited; r.MyInviteLive = true; r.MyRequest = JoinRequestStatuses.Waiting; }), Viewer(), Now));
        Assert.Equal(OutingMyStates.Requested, OutingFeedReader.MyState(Plan(r => r.MyRequest = JoinRequestStatuses.Waiting), Viewer(), Now));
        Assert.Equal(OutingMyStates.None, OutingFeedReader.MyState(Plan(), Viewer(), Now));
    }

    [Fact]
    public void Expired_invite_is_not_invited()
        => Assert.Equal(OutingMyStates.None, OutingFeedReader.MyState(Plan(r => { r.MyMember = TripMemberStatuses.Invited; r.MyInviteLive = false; }), Viewer(), Now));

    [Fact]
    public void Not_open_reasons()
    {
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(Plan(r => r.JoinGender = JoinGenders.Women), Viewer(SocialGenders.Male), Now));
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(Plan(r => r.JoinGender = JoinGenders.Women), Viewer(SocialGenders.Female, review: true), Now));
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(Plan(r => r.MemberCount = 6), Viewer(), Now));
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(Plan(r => r.RequestsFull = true), Viewer(), Now));
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(Plan(r => r.MyMember = TripMemberStatuses.Removed), Viewer(), Now));
        Assert.Equal(OutingMyStates.NotOpen, OutingFeedReader.MyState(
            Plan(r => { r.MyRequest = JoinRequestStatuses.Declined; r.MyRequestDecidedAt = Now.AddDays(-1); }), Viewer(), Now));
        Assert.Equal(OutingMyStates.None, OutingFeedReader.MyState(
            Plan(r => { r.MyRequest = JoinRequestStatuses.Declined; r.MyRequestDecidedAt = Now - SocialLimits.AskAgainAfter - TimeSpan.FromHours(1); }), Viewer(), Now));
        Assert.Equal(OutingMyStates.None, OutingFeedReader.MyState(Plan(r => r.JoinGender = JoinGenders.Women), Viewer(SocialGenders.Female), Now));
    }

    [Fact]
    public void Live_exact_plan_status()
        => Assert.Equal(OutingWireStatuses.Live, OutingFeedReader.Card(Plan(r => { r.StartDate = Today; r.EndDate = Today.AddDays(1); }), Viewer(), true, Now, Today).Status);
}
