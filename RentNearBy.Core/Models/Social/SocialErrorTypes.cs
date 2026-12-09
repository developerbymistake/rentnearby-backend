using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models.Social;

// Wire table of the outing, join, invite, chat and profile routes: type -> HTTP status and default message (frozen contract,
// LANES 2.2). The app switches on the type; messages are fallbacks. Friend types live in FriendErrorTypes, trip sharing and
// expense types in BuddyErrorTypes; StatusOf / MessageOf fall through Social -> Buddy -> Friend.
public static class SocialErrorTypes
{
    // 400
    public const string InvalidPlan = "InvalidPlan";
    public const string TextNotAllowed = "TextNotAllowed";
    public const string TextTooLong = "TextTooLong";
    public const string TripDatesInvalid = "TripDatesInvalid";
    public const string TripTooLong = "TripTooLong";
    public const string PeopleInvalid = "PeopleInvalid";
    public const string SightseeingDatesInvalid = "SightseeingDatesInvalid";
    public const string EventTaxiShape = "EventTaxiShape";
    public const string StayDatesOutsideTrip = "StayDatesOutsideTrip";
    public const string Under18 = "Under18";
    public const string InvalidProfile = "InvalidProfile";
    public const string InvalidPost = "InvalidPost";
    public const string InvalidCities = "InvalidCities";
    public const string InvalidArea = "InvalidArea";
    public const string PhotosMinimum = "PhotosMinimum";
    public const string PhotosMax = "PhotosMax";
    public const string PhotoPlanInvalid = "PhotoPlanInvalid";
    public const string UseBatchPhotos = "UseBatchPhotos";
    public const string PhotosRequired = "PhotosRequired";
    public const string LanguagesRequired = "LanguagesRequired";
    // Photo check (/face): protocol errors that create no check. The user text never says which part was wrong.
    public const string FaceFramesInvalid = "FaceFramesInvalid";
    public const string FaceLocationMissing = "FaceLocationMissing";

    // 403
    public const string SeekerOnly = "SeekerOnly";
    public const string ProfileRequired = "ProfileRequired";
    // {joinGender, reason: "men" | "women" | "other"}.
    public const string GenderRuleRefused = "GenderRuleRefused";
    // {feature, canUpgrade, planState}.
    public const string PlusRequired = "PlusRequired";
    // {until}.
    public const string SocialOnHold = "SocialOnHold";
    public const string IdentityLocked = "IdentityLocked";
    public const string CannotMessage = "CannotMessage";
    public const string GuidelinesNotAccepted = "GuidelinesNotAccepted";
    // {state: NeedsPhotos | NotVerified | UnderReview | Rejected}: create and join need a verified photo check (only while FACE_GATE is on).
    public const string FaceVerifyRequired = "FaceVerifyRequired";

    // 404
    public const string RoomNotFound = "RoomNotFound";

    // 409
    // LimitData.
    public const string PlanLimitReached = "PlanLimitReached";
    public const string EventLimitReached = "EventLimitReached";
    public const string RideLimitReached = "RideLimitReached";
    // OWNER only: {kind, canUpgrade, planState, lockReason}.
    public const string ItemLockedByPlan = "ItemLockedByPlan";
    // Every non-owner on a locked outing; the body has no billing word.
    public const string OutingReadOnly = "OutingReadOnly";
    public const string OutingHidden = "OutingHidden";
    public const string TripNotStarted = "TripNotStarted";
    public const string LocationRequired = "LocationRequired";
    // {version}.
    public const string TripVersionConflict = "TripVersionConflict";
    // {joined}.
    public const string SeatsBelowJoined = "SeatsBelowJoined";
    // {count}.
    public const string RemoveMembersFirst = "RemoveMembersFirst";
    // {tripId}.
    public const string UseJoinRequest = "UseJoinRequest";
    public const string TripRequestsFull = "TripRequestsFull";
    public const string AlreadyMember = "AlreadyMember";
    public const string AlreadyRequested = "AlreadyRequested";
    // {availableAt}.
    public const string AskAgainLater = "AskAgainLater";
    public const string CannotRejoin = "CannotRejoin";
    public const string JoinClosed = "JoinClosed";
    public const string JoinRequestGone = "JoinRequestGone";
    // {joinGender}.
    public const string TripGenderMismatch = "TripGenderMismatch";
    public const string TripDatesLocked = "TripDatesLocked";
    public const string EventTooSoon = "EventTooSoon";
    public const string StayNotForEvents = "StayNotForEvents";
    public const string TaxiNotForRides = "TaxiNotForRides";
    public const string TripNotPostable = "TripNotPostable";
    public const string TripArchived = RentNearBy.Core.Models.TripErrorTypes.TripArchived;
    public const string CouldNotAdd = "CouldNotAdd";
    public const string AwaitingReply = "AwaitingReply";
    public const string NotAllowed = "NotAllowed";
    // {nextAllowedAt}.
    public const string NameChangeTooSoon = "NameChangeTooSoon";
    public const string OnlyOwnerSends = "OnlyOwnerSends";
    public const string FaceAlreadyVerified = "FaceAlreadyVerified";
    public const string FaceAttemptActive = "FaceAttemptActive";
    public const string FaceSessionExpired = "FaceSessionExpired";

    // 410
    public const string MessageGone = "MessageGone";

    // 422
    public const string PlaceOutsideCity = "PlaceOutsideCity";

    // 429
    // {nextAllowedAt}.
    public const string CreateLimit = "CreateLimit";
    // {open, max, canUpgrade}.
    public const string JoinRequestLimit = "JoinRequestLimit";
    // {limit, used, canUpgrade, availableAt, serverNow}; a rolling 24 h window.
    public const string NewChatLimit = "NewChatLimit";
    // {nextAllowedAt, retryAfterSeconds}: one feedback a week.
    public const string FeedbackTooSoon = "FeedbackTooSoon";
    public const string FaceTriesExhausted = "FaceTriesExhausted";

    // 503
    public const string CityCatalogUnavailable = "CityCatalogUnavailable";
    public const string FaceBusy = "FaceBusy";
    public const string FaceDisabled = "FaceDisabled";

    // Same wire strings as the tables that own them.
    public const string PersonNotFound = FriendErrorTypes.PersonNotFound;
    public const string SelfRequest = FriendErrorTypes.SelfRequest;
    public const string FriendRequestsOnHold = FriendErrorTypes.FriendRequestsOnHold;
    public const string FriendLimit = FriendErrorTypes.FriendLimit;
    public const string TripNotFound = BuddyErrorTypes.TripNotFound;
    public const string TripFull = BuddyErrorTypes.TripFull;
    public const string TripCompleted = BuddyErrorTypes.TripCompleted;
    public const string NotTripOwner = BuddyErrorTypes.NotTripOwner;
    public const string TripHasOpenBalances = BuddyErrorTypes.TripHasOpenBalances;
    public const string OpensAtStart = BuddyErrorTypes.OpensAtStart;
    public const string TooManyRequests = BuddyErrorTypes.TooManyRequests;
    public const string PlanLocked = TaxiRequestErrorTypes.PlanLocked;
    public const string TripDatesRequired = TaxiRequestErrorTypes.TripDatesRequired;
    public const string DayInPast = TaxiRequestErrorTypes.DayInPast;

    public const string ReadOnlyMessage = "This plan is read-only right now.";

    private static readonly Dictionary<string, (int Status, string Message)> Table = new()
    {
        [InvalidPlan] = (400, "Check your plan details."),
        [TextNotAllowed] = (400, "Remove phone numbers, emails, links and emoji."),
        [TextTooLong] = (400, "This text is too long."),
        [TripDatesInvalid] = (400, "Check your dates."),
        [TripTooLong] = (400, "A trip can be 5 nights at most."),
        [PeopleInvalid] = (400, "Check the number of people."),
        [SightseeingDatesInvalid] = (400, "Pick sightseeing days inside your trip dates."),
        [EventTaxiShape] = (400, "An event taxi is a pickup only."),
        [StayDatesOutsideTrip] = (400, "Pick stay dates inside your trip dates."),
        [Under18] = (400, "Bakhli is for people who are 18 or over."),
        [InvalidProfile] = (400, "Check your profile details."),
        [InvalidPost] = (400, "Check your trip details."),
        [InvalidCities] = (400, "Pick cities from one state."),
        [InvalidArea] = (400, "Pick a district from the list."),
        [PhotosMinimum] = (400, "Keep at least 2 photos."),
        [PhotosMax] = (400, "You can add up to 3 photos."),
        [PhotoPlanInvalid] = (400, "Check your photos and try again."),
        [UseBatchPhotos] = (400, "Update your photos from the Photos page."),
        [PhotosRequired] = (400, "Add at least 2 photos."),
        [LanguagesRequired] = (400, "Pick 1 to 5 languages."),
        [FaceFramesInvalid] = (400, "We could not verify you. Please try again."),
        [FaceLocationMissing] = (400, "We need your location to verify your profile. Please allow it to continue."),

        [SeekerOnly] = (403, AuthPolicies.SeekerOnlyMessage),
        [ProfileRequired] = (403, "Complete your profile first."),
        [GenderRuleRefused] = (403, "Pick Anyone for this plan."),
        [PlusRequired] = (403, "This is a Bakhli Plus feature."),
        [SocialOnHold] = (403, "You cannot do this right now."),
        [IdentityLocked] = (403, "Gender and birth date cannot be changed. Contact support if they are wrong."),
        [CannotMessage] = (403, "You cannot message this person."),
        [GuidelinesNotAccepted] = (403, "Read and accept the chat guidelines first."),
        [FaceVerifyRequired] = (403, "Verify your photo first."),

        [RoomNotFound] = (404, "Chat not found."),

        [PlanLimitReached] = (409, "You have reached your plans limit."),
        [EventLimitReached] = (409, "You have reached your events limit."),
        [RideLimitReached] = (409, "You have reached your rides limit."),
        [ItemLockedByPlan] = (409, "This is locked. Subscribe to unlock it, or delete it."),
        [OutingReadOnly] = (409, ReadOnlyMessage),
        [OutingHidden] = (409, "This is not available right now."),
        [TripNotStarted] = (409, "This has not started yet."),
        [LocationRequired] = (409, "Turn on location to see events near you."),
        [TripVersionConflict] = (409, "Updated on another device. Refresh."),
        [SeatsBelowJoined] = (409, "People have already joined."),
        [RemoveMembersFirst] = (409, "Remove the other travellers first."),
        [UseJoinRequest] = (409, "Send a request to join."),
        [TripRequestsFull] = (409, "This has enough requests for now."),
        [AlreadyMember] = (409, "You are already in."),
        [AlreadyRequested] = (409, "You already asked to join."),
        [AskAgainLater] = (409, "You can ask again later."),
        [CannotRejoin] = (409, "You can no longer join this."),
        [JoinClosed] = (409, "This is not taking requests."),
        [JoinRequestGone] = (409, "This request is no longer waiting."),
        [TripGenderMismatch] = (409, "This is for one gender only."),
        [TripDatesLocked] = (409, "Travellers have joined. The dates cannot move into the past."),
        [PlanLocked] = (409, "A taxi or stay is booked. Cancel it to change this."),
        [TripDatesRequired] = (409, "Pick exact dates first."),
        [DayInPast] = (409, "This date has passed."),
        [EventTooSoon] = (409, "This event starts too soon for a taxi."),
        [StayNotForEvents] = (409, "Stays are for plans, not events."),
        [TaxiNotForRides] = (409, "Taxi is not available for a bike ride."),
        [TripNotPostable] = (409, "This trip is complete."),
        [TripArchived] = (409, RentNearBy.Core.Models.TripArchive.ArchivedMessage),
        [CouldNotAdd] = (409, "This person cannot join right now."),
        [AwaitingReply] = (409, "Wait for a reply before you send more."),
        [NotAllowed] = (409, "This cannot be done here."),
        [NameChangeTooSoon] = (409, "You can change your name once every 14 days."),
        [OnlyOwnerSends] = (409, "Only the owner can send messages in this chat."),
        [FaceAlreadyVerified] = (409, "Your profile is already verified."),
        [FaceAttemptActive] = (409, "Your photo check is already in progress."),
        [FaceSessionExpired] = (409, "This took too long. Please try again."),

        [MessageGone] = (410, "This message is gone."),

        [PlaceOutsideCity] = (422, "Pick a city in the same district."),

        [CreateLimit] = (429, "You have created a lot today. Try again later."),
        [JoinRequestLimit] = (429, "You have reached your open join requests."),
        [NewChatLimit] = (429, "You have used your new chats for today."),
        [FeedbackTooSoon] = (429, "You can send feedback once a week. Try again later."),
        [FaceTriesExhausted] = (429, "You have used all tries for today. Please try again tomorrow."),

        [CityCatalogUnavailable] = (503, "Cities are not available right now. Try again."),
        [FaceBusy] = (503, "Many people are verifying right now. Please try again in a few minutes."),
        [FaceDisabled] = (503, "Please try again in a little while."),
    };

    // Every wire type of the frozen contract (LANES 2.2) with its HTTP status, whichever table owns the message.
    public static readonly IReadOnlyDictionary<string, int> Contract = new Dictionary<string, int>
    {
        [InvalidPlan] = 400, [TextNotAllowed] = 400, [TextTooLong] = 400, [SelfRequest] = 400,
        [TripDatesInvalid] = 400, [TripTooLong] = 400, [PeopleInvalid] = 400, [SightseeingDatesInvalid] = 400,
        [EventTaxiShape] = 400, [StayDatesOutsideTrip] = 400,
        [SeekerOnly] = 403, [ProfileRequired] = 403, [GenderRuleRefused] = 403, [PlusRequired] = 403, [SocialOnHold] = 403,
        [FriendRequestsOnHold] = 403, [NotTripOwner] = 403, [IdentityLocked] = 403,
        [TripNotFound] = 404, [PersonNotFound] = 404,
        [PlanLimitReached] = 409, [EventLimitReached] = 409, [RideLimitReached] = 409, [ItemLockedByPlan] = 409, [OutingReadOnly] = 409, [OutingHidden] = 409,
        [TripNotStarted] = 409, [TripCompleted] = 409, [LocationRequired] = 409, [TripVersionConflict] = 409,
        [SeatsBelowJoined] = 409, [RemoveMembersFirst] = 409, [UseJoinRequest] = 409, [TripFull] = 409, [TripRequestsFull] = 409,
        [AlreadyMember] = 409, [AlreadyRequested] = 409, [AskAgainLater] = 409, [CannotRejoin] = 409, [JoinClosed] = 409,
        [JoinRequestGone] = 409, [TripGenderMismatch] = 409, [TripDatesLocked] = 409, [PlanLocked] = 409,
        [TripDatesRequired] = 409, [DayInPast] = 409, [EventTooSoon] = 409, [StayNotForEvents] = 409, [TaxiNotForRides] = 409, [TripHasOpenBalances] = 409,
        [FriendErrorTypes.AlreadyFriends] = 409, [FriendErrorTypes.FriendWaitingLimit] = 409,
        [FriendErrorTypes.FriendResendCooldown] = 409, [FriendLimit] = 409, [FriendErrorTypes.CannotAddNow] = 409,
        [FriendErrorTypes.RequestEnded] = 409,
        [PlaceOutsideCity] = 422,
        [CreateLimit] = 429, [JoinRequestLimit] = 429, [FriendErrorTypes.FriendDailyLimit] = 429, [NewChatLimit] = 429,
        [TooManyRequests] = 429, [FeedbackTooSoon] = 429,
        [CityCatalogUnavailable] = 503,
    };

    // Wire strings that must never come back (contract "Deleted" and "Not created").
    public static readonly IReadOnlyList<string> Removed =
    [
        "TripLimitReached", "PublicTrip" + "Limit", "PublishLimit", "TripInactive" + "ByPlan", "TripPostNotFound", "PostLocked", "NoPlaces",
        "Following" + "Limit", "NotFol" + "lower", "RequestGone", "TryLater", "FieldLocked", "PlanQuotaFull", "Stale", "OutingLimitReached",
        "FriendRequestLimit", "FriendRequestReceived",
    ];

    public static IReadOnlyCollection<string> All => Table.Keys;

    public static int StatusOf(string type) => Table.TryGetValue(type, out var e) ? e.Status : BuddyErrorTypes.StatusOf(type);

    public static string MessageOf(string type) => Table.TryGetValue(type, out var e) ? e.Message : BuddyErrorTypes.MessageOf(type);

    // A plan cap answered with the limit sheet (409 LimitData) or with a Plus prompt (429).
    public static bool IsCap(string type)
        => type is PlanLimitReached or EventLimitReached or RideLimitReached or JoinRequestLimit or NewChatLimit or FriendErrorTypes.FriendDailyLimit;
}
