namespace RentNearBy.Core.Models.Outings;

internal static class OutingSqlList
{
    public static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

// Trips.Kind. Wire: "plan" | "event" | "ride".
public static class OutingKinds
{
    public const string Plan = "P";
    public const string Event = "E";
    public const string Ride = "R";
    public const string WirePlan = "plan";
    public const string WireEvent = "event";
    public const string WireRide = "ride";

    public static readonly IReadOnlyList<string> All = [Plan, Event, Ride];
    public static readonly string SqlList = OutingSqlList.List(All);

    public static string ToWire(string code) => code switch
    {
        Event => WireEvent,
        Ride => WireRide,
        _ => WirePlan,
    };

    public static string? FromWire(string? wire) => wire switch
    {
        WirePlan => Plan,
        WireEvent => Event,
        WireRide => Ride,
        _ => null,
    };

    // Event or ride: one start instant (EventAt).
    public static bool IsTimed(string kind) => kind is Event or Ride;

    // Plan or ride: an Atlas destination city (+ spot), places, stay and expenses.
    public static bool HasDestination(string kind) => kind is Plan or Ride;
}

// Trips.State. D is a tombstone and is never sent.
public static class OutingStates
{
    public const string Active = "A";
    public const string Completed = "C";
    public const string Deleted = "D";

    public static readonly IReadOnlyList<string> All = [Active, Completed, Deleted];
    public static readonly string SqlList = OutingSqlList.List(All);
}

// Trips.Visibility. Wire: "public" | "friends" | "private". Immutable after insert.
public static class OutingVisibilities
{
    public const string Public = "P";
    public const string Friends = "F";
    public const string InviteOnly = "I";
    public const string WirePublic = "public";
    public const string WireFriends = "friends";
    public const string WirePrivate = "private";

    public static readonly IReadOnlyList<string> All = [Public, Friends, InviteOnly];
    public static readonly string SqlList = OutingSqlList.List(All);

    public static string ToWire(string code) => code switch
    {
        Public => WirePublic,
        Friends => WireFriends,
        _ => WirePrivate,
    };

    public static string? FromWire(string? wire) => wire switch
    {
        WirePublic => Public,
        WireFriends => Friends,
        WirePrivate => InviteOnly,
        _ => null,
    };
}

// Trips.DateMode (plans only; NULL for an event). Wire "exact" | "rough"; a card also uses "at" for an event.
public static class OutingDateModes
{
    public const string Exact = "X";
    public const string Rough = "R";
    public const string WireExact = "exact";
    public const string WireRough = "rough";
    public const string WireAt = "at";

    public static readonly IReadOnlyList<string> All = [Exact, Rough];
    public static readonly string SqlList = OutingSqlList.List(All);

    public static string? FromWire(string? wire) => wire switch
    {
        WireExact => Exact,
        WireRough => Rough,
        _ => null,
    };
}

// OutingCardDto.status.
public static class OutingWireStatuses
{
    public const string Upcoming = "upcoming";
    public const string Live = "live";
    public const string Completed = "completed";

    // Live = an exact plan with StartDate <= todayIst <= EndDate, or a ride from its IST day until it completes (a ride with a
    // booked stay stays active the day after).
    public static string Of(string state, string kind, string? dateMode, DateOnly? startDate, DateOnly? endDate, DateOnly todayIst)
    {
        if (state != OutingStates.Active) return Completed;
        if (kind == OutingKinds.Ride) return startDate is { } day && day <= todayIst ? Live : Upcoming;
        return kind == OutingKinds.Plan && dateMode == OutingDateModes.Exact
               && startDate is { } s && endDate is { } e && s <= todayIst && todayIst <= e
            ? Live
            : Upcoming;
    }
}

// OutingCardDto.myState.
public static class OutingMyStates
{
    public const string None = "none";
    public const string Owner = "owner";
    public const string Member = "member";
    public const string Invited = "invited";
    public const string Requested = "requested";
    public const string NotOpen = "notOpen";

    public static readonly IReadOnlyList<string> All = [None, Owner, Member, Invited, Requested, NotOpen];
}

// OutingPageDto.viewer.role.
public static class OutingViewerRoles
{
    public const string Owner = "owner";
    public const string Member = "member";
    public const string Invitee = "invitee";
    public const string Visitor = "visitor";

    public static readonly IReadOnlyList<string> All = [Owner, Member, Invitee, Visitor];
}

// OutingPageDto.viewer.notOpenReason.
public static class OutingNotOpenReasons
{
    public const string Full = "full";
    public const string Gender = "gender";
    public const string RequestsFull = "requestsFull";
    public const string Closed = "closed";
    public const string AskAgainLater = "askAgainLater";
    public const string CannotRejoin = "cannotRejoin";

    public static readonly IReadOnlyList<string> All = [Full, Gender, RequestsFull, Closed, AskAgainLater, CannotRejoin];
}

// lockReason of an owner card and of ItemLockedByPlan.
public static class OutingLockReasons
{
    public const string Plan = "plan";
    public const string OverLimit = "overLimit";

    public static readonly IReadOnlyList<string> All = [Plan, OverLimit];
}

// GET /trips/mine?tab=.
public static class OutingMineTabs
{
    public const string Mine = "mine";
    public const string Joined = "joined";
    public const string Past = "past";
    public const string Requested = "requested";

    public static readonly IReadOnlyList<string> All = [Mine, Joined, Past, Requested];
}

// Results of join, friend direct join and link redeem.
public static class OutingJoinStates
{
    public const string Requested = "requested";
    public const string Joined = "joined";
}

// InvitePreviewDto.redeemMode.
public static class InviteRedeemModes
{
    public const string Join = "join";
    public const string Request = "request";
}

// InviteCandidateDto.state.
public static class InviteCandidateStates
{
    public const string None = "none";
    public const string Invited = "invited";
    public const string Member = "member";
    public const string Requested = "requested";
    public const string Cannot = "cannot";

    public static readonly IReadOnlyList<string> All = [None, Invited, Member, Requested, Cannot];
}

// MemberRowDto.role.
public static class OutingMemberRoles
{
    public const string Admin = "admin";
    public const string Member = "member";
}

// PlusRequired.feature and the app's PlusGate features.
public static class PlusFeatures
{
    public const string WomenOnly = "womenOnly";
    public const string NearMe = "nearMe";
    public const string TravelMode = "travelMode";
    public const string ProfileViews = "profileViews";
    public const string GroupChat = "groupChat";
    public const string PeopleSearch = "peopleSearch";

    public static readonly IReadOnlyList<string> All = [WomenOnly, NearMe, TravelMode, ProfileViews, GroupChat, PeopleSearch];
}

// GET /trips/feed?kind=all: plans and events in one page. Not a stored kind.
public static class FeedKinds
{
    public const string WireAll = "all";
}

// GET /trips/feed?sort=. Letter = the part of a shared page key.
public static class FeedSorts
{
    public const string New = "new";
    public const string Start = "start";
    public const string Popular = "popular";

    public static readonly IReadOnlyList<string> All = [New, Start, Popular];

    public static string Letter(string sort) => sort switch
    {
        New => "n",
        Start => "s",
        Popular => "p",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown feed sort."),
    };
}

// GET /trips/people?sort=.
public static class PeopleSorts
{
    public const string Active = "active";
    public const string Distance = "distance";

    public static readonly IReadOnlyList<string> All = [Active, Distance];
}

// GET /trips/people?active=: last active today, inside 7 days or inside 30 days (IST days).
public static class PeopleActiveFilters
{
    public const string Today = "today";
    public const string Week = "week";
    public const string Month = "month";

    public static readonly IReadOnlyList<string> All = [Today, Week, Month];

    // Days back from today (0 = today only); null = unknown value.
    public static int? Days(string? value) => value switch
    {
        Today => 0,
        Week => 7,
        Month => 30,
        _ => null,
    };
}

// GET /trips/people?gender=.
public static class PeopleGenders
{
    public const string Male = "M";
    public const string Female = "F";

    public static readonly IReadOnlyList<string> All = [Male, Female];
}

// NearPeopleDto.state.
public static class NearPeopleStates
{
    public const string Open = "open";
    public const string Locked = "locked";

    public static readonly IReadOnlyList<string> All = [Open, Locked];
}

// Hub (ChatHub) server event PlanChanged {tripId, scope}; ids only. Friend changes use tripId null.
public static class OutingLive
{
    public const string Event = "PlanChanged";
    public const string WatchMethod = "WatchOuting";
    public const string UnwatchMethod = "UnwatchOuting";
    public const string JoinDistrictMethod = "JoinDistrict";

    public const string Requests = "requests";
    public const string Members = "members";
    public const string Page = "page";
    public const string Places = "places";
    public const string Limits = "limits";
    public const string Friends = "friends";
    public const string FriendRequests = "friendRequests";

    public static readonly IReadOnlyList<string> Scopes = [Requests, Members, Page, Places, Limits, Friends, FriendRequests];
    // Sent only to the outing_{id} watch group.
    public static readonly IReadOnlyList<string> WatchGroupScopes = [Page, Places];
    // Sent only to the affected user, tripId null.
    public static readonly IReadOnlyList<string> UserScopes = [Limits, Friends, FriendRequests];

    public static string WatchGroup(Guid tripId) => $"outing_{tripId}";
}

// GET /notices?tab=.
public static class NoticeTabs
{
    public const string All = "all";
    public const string Requests = "requests";
    public const string Plans = "plans";

    public static readonly IReadOnlyList<string> Values = [All, Requests, Plans];
}

// RequestInboxRowDto.kind.
public static class RequestInboxKinds
{
    public const string Friend = "friend";
    public const string Join = "join";
    public const string Invite = "invite";
}

// AdminAuditLog.Action / TargetType.
public static class AdminAuditActions
{
    public const string OutingHide = "OutingHide";
    public const string OutingUnhide = "OutingUnhide";
    public const string SocialHold = "SocialHold";
    public const string IdentityChange = "IdentityChange";
    public const string ReportSnapshotRead = "ReportSnapshotRead";
    public const string LoginFailed = "LoginFailed";
    public const string PasswordResetSent = "PasswordResetSent";
    public const string PasswordResetFailed = "PasswordResetFailed";
    public const string PasswordReset = "PasswordReset";
    public const string FeedbackClear = "FeedbackClear";
    public const string OfficialChatSend = "OfficialChatSend";
    public const string OfficialChatDelete = "OfficialChatDelete";
    public const string OfficialChatWelcomeEdit = "OfficialChatWelcomeEdit";
    public const string FaceApprove = "FaceApprove";
    public const string FaceReject = "FaceReject";
    public const string FaceRetake = "FaceRetake";
    public const string FaceSelfieView = "FaceSelfieView";
    public const string FaceCheckView = "FaceCheckView";
    public const string FaceDuplicateDismiss = "FaceDuplicateDismiss";
    public const string FaceReset = "FaceReset";
    public const string FaceReverify = "FaceReverify";
    public const string FaceSwitch = "FaceSwitch";
    public const string PhotoSafetySetting = "PhotoSafetySetting";

    public const int ActionMax = 40;
    public const int TargetTypeMax = 20;
    public const int ReasonMin = 3;
    public const int ReasonMax = 200;

    public const string TargetTrip = "Trip";
    public const string TargetUser = "User";
    public const string TargetReport = "Report";
    public const string TargetAdmin = "Admin";
    public const string TargetFeedback = "Feedback";
    public const string TargetOfficialChat = "OfficialChat";
    public const string TargetFaceCheck = "FaceCheck";
    public const string TargetFeatureFlag = "FeatureFlag";
    public const string TargetPhotoSafety = "PhotoSafety";

    // A reason of at least ReasonMin characters is a DB rule for these.
    public static readonly IReadOnlyList<string> ReasonRequired = [OutingHide, SocialHold];
    public static readonly string ReasonRequiredSqlList = OutingSqlList.List(ReasonRequired);
}
