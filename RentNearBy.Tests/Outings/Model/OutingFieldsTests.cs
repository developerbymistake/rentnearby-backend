using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Outings.Model;

public class OutingFieldsTests
{
    [Fact]
    public void Title_IsCleanedAndKept()
    {
        var t = OutingFields.Title("  Nainital   with friends ");
        Assert.True(t.Ok);
        Assert.Equal("Nainital with friends", t.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ab")]
    public void Title_Under3Characters_IsInvalidPlan(string? input)
    {
        var t = OutingFields.Title(input);
        Assert.Equal(SocialErrorTypes.InvalidPlan, t.Error!.ErrorType);
        Assert.Equal(OutingFields.FieldTitle, t.Error.Field);
    }

    [Fact]
    public void Title_3And60Characters_AreTheEdges()
    {
        Assert.True(OutingFields.Title("abc").Ok);
        Assert.True(OutingFields.Title(new string('a', 60)).Ok);
        var tooLong = OutingFields.Title(new string('a', 61));
        Assert.Equal(SocialErrorTypes.TextTooLong, tooLong.Error!.ErrorType);
        Assert.Equal(60, tooLong.Error.Max);
    }

    [Fact]
    public void Title_WithContactData_IsRefused_NeverMasked()
    {
        var t = OutingFields.Title("Call 9876543210 now");
        Assert.Equal(SocialErrorTypes.TextNotAllowed, t.Error!.ErrorType);
        Assert.Equal(PlainText.ReasonContact, t.Error.Reason);
        Assert.Equal(string.Empty, t.Value);
    }

    [Fact]
    public void Title_WithEmoji_IsRefused()
    {
        var t = OutingFields.Title("Goa " + char.ConvertFromUtf32(0x1F3D6));
        Assert.Equal(SocialErrorTypes.TextNotAllowed, t.Error!.ErrorType);
        Assert.Equal(PlainText.ReasonEmoji, t.Error.Reason);
    }

    [Fact]
    public void About_MayBeEmpty_AndMasksContactData()
    {
        Assert.True(OutingFields.About(null).Ok);
        Assert.Equal(string.Empty, OutingFields.About("   ").Value);
        var masked = OutingFields.About("Lake walk. Ping me on 98765 43210.");
        Assert.True(masked.Ok);
        Assert.Contains(ContactMask.Mark, masked.Value);
    }

    [Fact]
    public void About_OnlyContactData_IsRefused()
    {
        var a = OutingFields.About("9876543210");
        Assert.Equal(SocialErrorTypes.TextNotAllowed, a.Error!.ErrorType);
        Assert.Equal(PlainText.ReasonContact, a.Error.Reason);
    }

    [Fact]
    public void About_Over500Characters_IsTooLong()
    {
        Assert.True(OutingFields.About(new string('a', 500)).Ok);
        var a = OutingFields.About(new string('a', 501));
        Assert.Equal(SocialErrorTypes.TextTooLong, a.Error!.ErrorType);
        Assert.Equal(OutingFields.FieldAbout, a.Error.Field);
        Assert.Equal(500, a.Error.Max);
    }

    [Fact]
    public void About_KeepsLineBreaks()
        => Assert.Equal("Day one\nDay two", OutingFields.About("Day one\nDay two").Value);

    [Fact]
    public void Note_IsOptional_AndAtMost200Characters()
    {
        Assert.True(OutingFields.Note(null).Ok);
        Assert.True(OutingFields.Note(new string('a', 200)).Ok);
        Assert.Equal(200, OutingFields.Note(new string('a', 201)).Error!.Max);
    }

    [Fact]
    public void Feedback_Is10To2000Characters()
    {
        Assert.Equal(PlainText.ReasonShort, OutingFields.Feedback("too short").Error!.Reason);
        Assert.True(OutingFields.Feedback("long enough").Ok);
        Assert.True(OutingFields.Feedback(new string('a', 2000)).Ok);
        Assert.Equal(SocialErrorTypes.TextTooLong, OutingFields.Feedback(new string('a', 2001)).Error!.ErrorType);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(11, true)]
    [InlineData(12, false)]
    public void Seats_Are1To11(int seats, bool ok) => Assert.Equal(ok, OutingFields.IsValidSeats(seats));

    [Theory]
    [InlineData("plan", true)]
    [InlineData("event", true)]
    [InlineData("Plan", false)]
    [InlineData("P", false)]
    [InlineData(null, false)]
    public void Kind_IsTheLowercaseWireWord(string? wire, bool ok) => Assert.Equal(ok, OutingFields.IsValidKind(wire));

    [Theory]
    [InlineData("public", true)]
    [InlineData("friends", true)]
    [InlineData("private", true)]
    [InlineData("Public", false)]
    [InlineData("invite", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public void Visibility_HasThreeWireValues(string? wire, bool ok) => Assert.Equal(ok, OutingFields.IsValidVisibility(wire));

    [Theory]
    [InlineData("A", true)]
    [InlineData("M", true)]
    [InlineData("F", true)]
    [InlineData("women", false)]
    [InlineData(null, false)]
    public void JoinGender_IsAMF(string? code, bool ok) => Assert.Equal(ok, OutingFields.IsValidJoinGender(code));

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(0, 2, false)]
    [InlineData(12, 0, true)]
    [InlineData(1, 11, true)]
    [InlineData(2, 11, false)]
    [InlineData(13, 0, false)]
    [InlineData(2, -1, false)]
    public void Party_NeedsOneAdult_AndAtMost12People(int adults, int children, bool ok)
        => Assert.Equal(ok, OutingFields.IsValidParty(adults, children));

    [Fact]
    public void Seats_GoingAndLeft_FollowTheSeatRule()
    {
        Assert.Equal(1, OutingFields.GoingCount(0));
        Assert.Equal(3, OutingFields.GoingCount(2));
        Assert.Equal(4, OutingFields.SeatsLeft(6, 2));
        Assert.Equal(0, OutingFields.SeatsLeft(6, 6));
        Assert.True(OutingFields.SeatsCoverMembers(5, 5));
        Assert.False(OutingFields.SeatsCoverMembers(4, 5));
    }

    [Fact]
    public void DefaultParty_IsEveryoneGoing_CappedAt12()
    {
        Assert.Equal((1, 0), OutingFields.DefaultParty(0));
        Assert.Equal((4, 0), OutingFields.DefaultParty(3));
        Assert.Equal((12, 0), OutingFields.DefaultParty(40));
    }

    [Theory]
    [InlineData(29.38, 79.45, true)]
    [InlineData(91, 79.45, false)]
    [InlineData(29.38, 181, false)]
    [InlineData(0, 0, false)]
    public void Coordinates_AreInsideTheGlobe_AndNotNullIsland(double lat, double lng, bool ok)
        => Assert.Equal(ok, OutingFields.IsValidCoordinates(lat, lng));

    [Fact]
    public void ErrorData_CarriesTheContractMembers()
    {
        Assert.Equal("{\"field\":\"title\"}", Json.Of(new OutingFieldError(SocialErrorTypes.InvalidPlan, "title").Data));
        Assert.Equal("{\"field\":\"about\",\"reason\":\"emoji\"}", Json.Of(new OutingFieldError(SocialErrorTypes.TextNotAllowed, "about", "emoji").Data));
        Assert.Equal("{\"field\":\"title\",\"max\":60}", Json.Of(new OutingFieldError(SocialErrorTypes.TextTooLong, "title", null, 60).Data));
    }
}
