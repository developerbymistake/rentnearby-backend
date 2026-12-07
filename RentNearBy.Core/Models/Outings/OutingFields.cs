using RentNearBy.Core.Models.Social;

namespace RentNearBy.Core.Models.Outings;

// A refused field: the wire error type and its data ({field} / {field, reason} / {field, max}).
public sealed record OutingFieldError(string ErrorType, string Field, string? Reason = null, int? Max = null)
{
    public object Data => ErrorType switch
    {
        SocialErrorTypes.TextNotAllowed => new { field = Field, reason = Reason },
        SocialErrorTypes.TextTooLong => new { field = Field, max = Max },
        _ => new { field = Field },
    };
}

public sealed record OutingText(string Value, OutingFieldError? Error)
{
    public bool Ok => Error is null;
}

// Pure field rules of create, edit, travel details, join note and feedback. The validators and the services call these;
// the app mirrors the numbers from OutingLimits.
public static class OutingFields
{
    public const string FieldKind = "kind";
    public const string FieldTitle = "title";
    public const string FieldAbout = "about";
    public const string FieldSeats = "seats";
    public const string FieldJoinGender = "joinGender";
    public const string FieldVisibility = "visibility";
    public const string FieldCityKey = "cityKey";
    public const string FieldWhen = "when";
    public const string FieldEventAt = "eventAt";
    public const string FieldDevicePoint = "devicePoint";
    public const string FieldClientTripId = "clientTripId";
    public const string FieldClientRequestId = "clientRequestId";
    public const string FieldVersion = "version";
    public const string FieldDay = "day";
    public const string FieldPlaces = "places";
    public const string FieldSpotId = "spotId";
    public const string FieldMeet = "meet";
    public const string FieldMeetLandmark = "meetLandmark";
    public const string SpotRefPrefix = "spot:";
    public const string FieldNote = "note";
    public const string FieldText = "text";

    // 3..60 characters, no emoji, no contact data.
    public static OutingText Title(string? input)
    {
        var r = PlainText.CleanStrict(input);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldTitle, r.Error);
        if (r.Text.Length > OutingLimits.TitleMax) return TooLong(FieldTitle, OutingLimits.TitleMax);
        if (r.Text.Length < OutingLimits.TitleMin) return Fail(SocialErrorTypes.InvalidPlan, FieldTitle);
        return new OutingText(r.Text, null);
    }

    // 0..500 characters; contact data is masked, a text that is only contact data is refused.
    public static OutingText About(string? input)
    {
        var r = PlainText.Clean(input, keepLineBreaks: true);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldAbout, r.Error);
        if (r.Masked && ContactMask.IsOnlyMarks(r.Text)) return Fail(SocialErrorTypes.TextNotAllowed, FieldAbout, PlainText.ReasonContact);
        if (r.Text.Length > OutingLimits.AboutMax) return TooLong(FieldAbout, OutingLimits.AboutMax);
        return new OutingText(r.Text, null);
    }

    // Ride meeting place name: 2..120 characters, the title's text rules.
    public static OutingText MeetName(string? input)
    {
        var r = PlainText.CleanStrict(input);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldMeet, r.Error);
        if (r.Text.Length > OutingLimits.MeetNameMax) return TooLong(FieldMeet, OutingLimits.MeetNameMax);
        if (r.Text.Length < OutingLimits.MeetNameMin) return Fail(SocialErrorTypes.InvalidPlan, FieldMeet);
        return new OutingText(r.Text, null);
    }

    // Ride meeting landmark: 3..120 characters, contact data masked, only contact data refused.
    public static OutingText MeetLandmark(string? input)
    {
        var r = PlainText.Clean(input);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldMeetLandmark, r.Error);
        if (r.Masked && ContactMask.IsOnlyMarks(r.Text)) return Fail(SocialErrorTypes.TextNotAllowed, FieldMeetLandmark, PlainText.ReasonContact);
        if (r.Text.Length > OutingLimits.MeetLandmarkMax) return TooLong(FieldMeetLandmark, OutingLimits.MeetLandmarkMax);
        if (r.Text.Length < OutingLimits.MeetLandmarkMin) return Fail(SocialErrorTypes.InvalidPlan, FieldMeetLandmark);
        return new OutingText(r.Text, null);
    }

    // Optional second line of the meeting place; anything unusable is dropped, never refused.
    public static string? MeetDetail(string? input)
    {
        var r = PlainText.CleanStrict(input);
        return r.Ok && r.Text.Length is > 0 and <= OutingLimits.MeetDetailMax ? r.Text : null;
    }

    // The meeting point must be inside the India box.
    public static bool IsValidMeetPoint(double? latitude, double? longitude)
        => latitude is { } lat && longitude is { } lng && double.IsFinite(lat) && double.IsFinite(lng)
           && lat is >= OutingLimits.IndiaLatMin and <= OutingLimits.IndiaLatMax
           && lng is >= OutingLimits.IndiaLngMin and <= OutingLimits.IndiaLngMax;

    // Optional join note, 0..200 characters, masked.
    public static OutingText Note(string? input)
    {
        var r = PlainText.Clean(input);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldNote, r.Error);
        if (r.Text.Length > OutingLimits.NoteMax) return TooLong(FieldNote, OutingLimits.NoteMax);
        return new OutingText(r.Text, null);
    }

    // POST /social/feedback: 10..2000 characters.
    public static OutingText Feedback(string? input)
    {
        var r = PlainText.Clean(input, keepLineBreaks: true);
        if (!r.Ok) return Fail(SocialErrorTypes.TextNotAllowed, FieldText, r.Error);
        if (r.Text.Length > OutingLimits.FeedbackMax) return TooLong(FieldText, OutingLimits.FeedbackMax);
        // Counted in code points, like the DB check char_length("Text").
        if (r.Text.EnumerateRunes().Count() < OutingLimits.FeedbackMin) return Fail(SocialErrorTypes.TextNotAllowed, FieldText, PlainText.ReasonShort);
        return new OutingText(r.Text, null);
    }

    public static bool IsValidSeats(int seats) => seats is >= OutingLimits.SeatsMin and <= OutingLimits.SeatsMax;

    public static bool IsValidKind(string? wire) => OutingKinds.FromWire(wire) is not null;

    public static bool IsValidVisibility(string? wire) => OutingVisibilities.FromWire(wire) is not null;

    public static bool IsValidJoinGender(string? code) => code is not null && JoinGenders.All.Contains(code);

    // Travel details: adults 1.., children 0.., together at most 12.
    public static bool IsValidParty(int adults, int children)
        => adults >= OutingLimits.AdultsMin && children >= 0 && children <= OutingLimits.ChildrenMax
           && adults + children <= OutingLimits.PartyMax;

    public static bool IsValidCoordinates(double latitude, double longitude)
        => latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 && !(latitude == 0 && longitude == 0);

    // Seats may never go below the people already in.
    public static bool SeatsCoverMembers(int seats, int memberCount) => seats >= memberCount;

    public static int SeatsLeft(int seats, int memberCount) => Math.Max(0, seats - memberCount);

    // The owner is counted in the avatars, never in the seats.
    public static int GoingCount(int memberCount) => memberCount + 1;

    // Default party shown by the taxi and stay sheets while Adults / Children are not set.
    public static (int Adults, int Children) DefaultParty(int memberCount)
        => (Math.Min(OutingLimits.PartyMax, GoingCount(memberCount)), 0);

    private static OutingText Fail(string type, string field, string? reason = null)
        => new(string.Empty, new OutingFieldError(type, field, reason));

    private static OutingText TooLong(string field, int max)
        => new(string.Empty, new OutingFieldError(SocialErrorTypes.TextTooLong, field, null, max));
}
