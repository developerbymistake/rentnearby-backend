namespace RentNearBy.Core.Models;

// Discriminator for NotificationEvent.Type — plain constants, no DB lookup table (matches
// ListingKinds's established idiom; a lookup table only pays
// for itself if types need to be admin-configurable at runtime, which isn't the case here). Add a
// new const here (and a matching wire-value entry below) for each new notification category —
// nothing else about the schema changes.
public static class NotificationTypes
{
    public const string RoleRequestApproved = "RoleRequestApproved";
    public const string RoleRequestRejected = "RoleRequestRejected";
    public const string StayApproved = "StayApproved";
    public const string StayRejected = "StayRejected";
    public const string TaxiApproved = "TaxiApproved";
    public const string TaxiRejected = "TaxiRejected";
    // Admin removed only the taxi display photo (the taxi stays live).
    public const string DriverPhotoRemoved = "DriverPhotoRemoved";
    // Admin removed the user's profile picture; the app asks for a new one.
    public const string ProfilePhotoRemoved = "ProfilePhotoRemoved";
    public const string PlanActivated = "PlanActivated";
    public const string PlanExpiring = "PlanExpiring";
    public const string PlanExpired = "PlanExpired";
    public const string PlanRenewed = "PlanRenewed";
    public const string PlanPaymentIssue = "PlanPaymentIssue";
    public const string PlanOnHold = "PlanOnHold";
    public const string PlanPaused = "PlanPaused";
    public const string PlanCarryOverActivated = "PlanCarryOverActivated";
    // Push-only (FCM notification_type for the seeker and admin job pushes), no NotificationEvent row.
    public const string StayJobPosted = "StayJobPosted";
    // Push-only admin pushes (plan.purchase.admin), no NotificationEvent row.
    public const string PlanPurchased = "PlanPurchased";
    public const string PlanChargebackReview = "PlanChargebackReview";
    // Push-only admin push (feedback.admin), no NotificationEvent row.
    public const string FeedbackReceived = "FeedbackReceived";
    public const string TripEnquiryReceived = "TripEnquiryReceived";
    public const string TripOfferReceived = "TripOfferReceived";
    public const string TripOfferAccepted = "TripOfferAccepted";
    public const string TripOfferDeclined = "TripOfferDeclined";
    public const string TripListingRemoved = "TripListingRemoved";
    public const string TripTravellerLeft = "TripTravellerLeft";
    public const string TripEnquiryExpired = "TripEnquiryExpired";
    public const string TripNotAvailable = "TripNotAvailable";
    public const string TripTravellerCancelled = "TripTravellerCancelled";
    public const string TripOwnerCancelled = "TripOwnerCancelled";
    public const string TripLeadReceived = "TripLeadReceived";
    public const string TripDriverFare = "TripDriverFare";
    public const string TripTaxiBookedByTraveller = "TripTaxiBookedByTraveller";
    public const string TripBookingChanged = "TripBookingChanged";
    public const string TripDriverConfirmed = "TripDriverConfirmed";
    public const string TripDriverDenied = "TripDriverDenied";
    public const string TripEnquiryClosedByAdmin = "TripEnquiryClosedByAdmin";
    public const string TripCounterReceived = "TripCounterReceived";
    public const string TripRevisedOffer = "TripRevisedOffer";
    public const string TripRevisedKept = "TripRevisedKept";
    public const string TripChangeRequest = "TripChangeRequest";
    public const string TripChangeAccepted = "TripChangeAccepted";
    public const string TripNoReply = "TripNoReply";
    public const string TripProblemReported = "TripProblemReported";
    public const string TripStartsIn15Days = "TripStartsIn15Days";
    public const string TripStartsIn7Days = "TripStartsIn7Days";
    public const string TripStartsIn3Days = "TripStartsIn3Days";
    public const string TripStartsToday = "TripStartsToday";
    public const string TripMarkComplete = "TripMarkComplete";
    public const string TripTravelEve = "TripTravelEve";
    // Push-only morning reminders (rnb.push outbox), no NotificationEvent row.
    public const string TripReminder = "TripReminder";
    // Taxi request system: the 12 visible notices of the contract table 10.3 plus the choose reminder (O7), then the push-only ring and ring end.
    public const string TaxiDriverAccepted = "TaxiDriverAccepted";
    public const string TaxiSelectionLapsed = "TaxiSelectionLapsed";
    public const string TaxiBooked = "TaxiBooked";
    public const string TaxiRequestEnded = "TaxiRequestEnded";
    public const string TaxiDriverWithdrew = "TaxiDriverWithdrew";
    public const string TaxiRateDriver = "TaxiRateDriver";
    public const string TaxiTripEnded = "TaxiTripEnded";
    public const string TaxiSelected = "TaxiSelected";
    public const string TaxiNotSelected = "TaxiNotSelected";
    public const string TaxiRequestClosed = "TaxiRequestClosed";
    public const string TaxiBookingCancelled = "TaxiBookingCancelled";
    public const string TaxiRingsMissed = "TaxiRingsMissed";
    public const string TaxiChooseDriver = "TaxiChooseDriver";
    public const string TaxiRequestRing = "TaxiRequestRing";
    public const string TaxiRequestRingEnded = "TaxiRequestRingEnded";
    // Friends, plans and events, expenses: push-only (outbox, NotificationId null); stored rows live in UserNotices.
    public const string FriendRequestReceived = "FriendRequestReceived";
    public const string FriendRequestAccepted = "FriendRequestAccepted";
    public const string TripInvite = "TripInvite";
    public const string TripMemberJoined = "TripMemberJoined";
    public const string TripPlanUpdated = "TripPlanUpdated";
    public const string TripMemberRemoved = "TripMemberRemoved";
    public const string TripDeletedForViewer = "TripDeletedForViewer";
    public const string TripExpensesUpdated = "TripExpensesUpdated";
    public const string TripExpenseRequest = "TripExpenseRequest";
    public const string TripExpenseRequestRejected = "TripExpenseRequestRejected";
    public const string TripSettleReminder = "TripSettleReminder";
    public const string TripPaymentSaidPaid = "TripPaymentSaidPaid";
    public const string TripPaymentReceived = "TripPaymentReceived";
    public const string TripPaymentWithdrawn = "TripPaymentWithdrawn";
    public const string TripPaymentNotReceived = "TripPaymentNotReceived";
    // Bakhli social (contract 3.6, 5): outbox pushes only; the stored rows live in UserNotices. Chat pushes have no inbox row.
    public const string SocialJoinRequest = "SocialJoinRequest";
    public const string SocialJoinAccepted = "SocialJoinAccepted";
    public const string SocialChatMessage = "SocialChatMessage";
    public const string SocialTripChatMessage = "SocialTripChatMessage";
    // The 07:00 IST nearby digest, and the one push to an owner whose outing reached 50 waiting requests.
    public const string SocialNearbyTrips = "SocialNearbyTrips";
    public const string SocialJoinRequestsFull = "SocialJoinRequestsFull";
    // Plans and events: admin hide, a member joined with the invite link, a friend of the owner joined directly.
    public const string PlanHidden = "PlanHidden";
    public const string LinkJoined = "LinkJoined";
    public const string FriendJoined = "FriendJoined";
    // The 08:00 IST "travellers viewed your profile yesterday" push (NotifyProfileViews), at most one a day.
    public const string ProfileViewed = "ProfileViewed";
    // The Sunday "friend requests are waiting" push, and a waiting join request closed because the seats filled.
    public const string FriendRequestsWaiting = "FriendRequestsWaiting";
    public const string JoinSeatsFull = "JoinSeatsFull";
    // A friend created a trip or an event (NotifyPlanUpdates), at most one per creator per IST day.
    public const string FriendNewOuting = "FriendNewOuting";
    // Travel levels (spec C): Notifications inbox row + outbox push, once per reached level (key levelup:{user}:{level}).
    public const string TravelLevelUp = "TravelLevelUp";
    // Owner roles (contract 5.3, R-0): outbox pushes with NotificationId null; the stored ones live in UserNotices.
    public const string StayEditApproved = "StayEditApproved";
    public const string StayEditRejected = "StayEditRejected";
    public const string FestivalReminder = "FestivalReminder";
    public const string PlanLimitsChanged = "PlanLimitsChanged";
    public const string OwnerMorningReminder = "OwnerMorningReminder";
    public const string PlansStarting = "PlansStarting";
    public const string OwnerBookingTomorrow = "OwnerBookingTomorrow";
    // Stay enquiry ring (owner order 2026-11-27): push-only (outbox, NotificationId null). The enquiry's own TripEnquiryReceived inbox row
    // and push are unchanged; the ring, its end and the missed ring never write an inbox row and never change the enquiry.
    public const string StayEnquiryRing = "StayEnquiryRing";
    public const string StayEnquiryRingEnded = "StayEnquiryRingEnded";
    public const string StayEnquiryRingMissed = "StayEnquiryRingMissed";
    // Notification pass 2026-12-04. Copy, route, args and dedupe key of each: InboxPushCopy / InboxPushKeys.
    public const string TripMemberLeft = "TripMemberLeft";
    public const string PlanHiddenOwner = "PlanHiddenOwner";
    public const string TripHostShared = "TripHostShared";
    public const string TravellerBookingTomorrow = "TravellerBookingTomorrow";
    // Inbox row of the traveller's morning reminder only: that push keeps the TripReminder wire value.
    public const string TripShortlistReminder = "TripShortlistReminder";
    public const string StayRemovedByAdmin = "StayRemovedByAdmin";
    public const string TaxiRemovedByAdmin = "TaxiRemovedByAdmin";
    public const string StayJobClosedByAdmin = "StayJobClosedByAdmin";
    public const string StayJobRemovedByAdmin = "StayJobRemovedByAdmin";
    public const string TaxiSelectionMissed = "TaxiSelectionMissed";
    // Their wire values "report" and "broadcast" are what the app reads.
    public const string ListingReported = "ListingReported";
    public const string Broadcast = "Broadcast";
    // Photo check (face verification). Inbox row + push to the traveller; push and inbox text is the same generic one for every reject (N-52).
    public const string FaceNotPassed = "FaceNotPassed";
    public const string FaceUnderReview = "FaceUnderReview";
    public const string FaceVerified = "FaceVerified";
    public const string FaceRejected = "FaceRejected";
    public const string FaceRetake = "FaceRetake";
    // Push-only admin push (throttled, carries the waiting count), no NotificationEvent row.
    public const string FaceReviewWaiting = "FaceReviewWaiting";

    public static readonly IReadOnlyList<string> FaceNoticeKinds = [FaceNotPassed, FaceUnderReview, FaceVerified, FaceRejected, FaceRetake];

    public static readonly IReadOnlyList<string> OwnerPushKinds =
    [
        StayEditApproved, StayEditRejected, FestivalReminder, PlanLimitsChanged, OwnerMorningReminder, PlansStarting,
        OwnerBookingTomorrow,
    ];

    public static readonly IReadOnlyList<string> BuddyPushKinds =
    [
        FriendRequestReceived, FriendRequestAccepted, TripInvite, TripMemberJoined, TripPlanUpdated, TripMemberRemoved,
        TripDeletedForViewer, TripExpensesUpdated, TripExpenseRequest, TripExpenseRequestRejected, TripSettleReminder, TripPaymentSaidPaid, TripPaymentReceived,
        TripPaymentWithdrawn, TripPaymentNotReceived,
        SocialJoinRequest, SocialJoinAccepted, SocialChatMessage,
        SocialTripChatMessage, SocialNearbyTrips, SocialJoinRequestsFull, PlanHidden, LinkJoined, FriendJoined, ProfileViewed,
        FriendRequestsWaiting, JoinSeatsFull, FriendNewOuting,
    ];

    // The lowercase-snake value sent as the FCM data payload's "notification_type" key — kept
    // paired here (not derived by naive case-conversion) so the PascalCase DB value and the wire
    // value can never silently diverge; notification_service.dart's _handleNotificationTap
    // switches on this exact string for its legacy per-type fallback.
    private static readonly Dictionary<string, string> WireValues = new()
    {
        [RoleRequestApproved] = "role_request_approved",
        [RoleRequestRejected] = "role_request_rejected",
        [StayApproved] = "stay_approved",
        [StayRejected] = "stay_rejected",
        [TaxiApproved] = "taxi_approved",
        [TaxiRejected] = "taxi_rejected",
        [DriverPhotoRemoved] = "driver_photo_removed",
        [ProfilePhotoRemoved] = "profile_photo_removed",
        [PlanActivated] = "plan_activated",
        [PlanExpiring] = "plan_expiring",
        [PlanExpired] = "plan_expired",
        [PlanRenewed] = "plan_renewed",
        [PlanPaymentIssue] = "plan_payment_issue",
        [PlanOnHold] = "plan_on_hold",
        [PlanPaused] = "plan_paused",
        [PlanCarryOverActivated] = "plan_carry_over_activated",
        [StayJobPosted] = "stay_job_posted",
        [PlanPurchased] = "plan_purchased",
        [PlanChargebackReview] = "plan_chargeback_review",
        [FeedbackReceived] = "feedback_received",
        [TripEnquiryReceived] = "trip_enquiry_received",
        [TripOfferReceived] = "trip_offer_received",
        [TripOfferAccepted] = "trip_offer_accepted",
        [TripOfferDeclined] = "trip_offer_declined",
        [TripListingRemoved] = "trip_listing_removed",
        [TripTravellerLeft] = "trip_traveller_left",
        [TripEnquiryExpired] = "trip_enquiry_expired",
        [TripNotAvailable] = "trip_not_available",
        [TripTravellerCancelled] = "trip_traveller_cancelled",
        [TripOwnerCancelled] = "trip_owner_cancelled",
        [TripLeadReceived] = "trip_lead_received",
        [TripDriverFare] = "trip_driver_fare",
        [TripTaxiBookedByTraveller] = "trip_taxi_booked_by_traveller",
        [TripBookingChanged] = "trip_booking_changed",
        [TripDriverConfirmed] = "trip_driver_confirmed",
        [TripDriverDenied] = "trip_driver_denied",
        [TripEnquiryClosedByAdmin] = "trip_enquiry_closed_by_admin",
        [TripCounterReceived] = "trip_counter_received",
        [TripRevisedOffer] = "trip_revised_offer",
        [TripRevisedKept] = "trip_revised_kept",
        [TripChangeRequest] = "trip_change_request",
        [TripChangeAccepted] = "trip_change_accepted",
        [TripNoReply] = "trip_no_reply",
        [TripProblemReported] = "trip_problem_reported",
        [TripStartsIn15Days] = "trip_starts_in_15_days",
        [TripStartsIn7Days] = "trip_starts_in_7_days",
        [TripStartsIn3Days] = "trip_starts_in_3_days",
        [TripStartsToday] = "trip_starts_today",
        [TripMarkComplete] = "trip_mark_complete",
        [TripTravelEve] = "trip_travel_eve",
        [TripReminder] = "trip_reminder",
        [TaxiDriverAccepted] = "taxi_driver_accepted",
        [TaxiSelectionLapsed] = "taxi_selection_lapsed",
        [TaxiBooked] = "taxi_booked",
        [TaxiRequestEnded] = "taxi_request_ended",
        [TaxiDriverWithdrew] = "taxi_driver_withdrew",
        [TaxiRateDriver] = "taxi_rate_driver",
        [TaxiTripEnded] = "taxi_trip_ended",
        [TaxiSelected] = "taxi_selected",
        [TaxiNotSelected] = "taxi_not_selected",
        [TaxiRequestClosed] = "taxi_request_closed",
        [TaxiBookingCancelled] = "taxi_booking_cancelled",
        [TaxiRingsMissed] = "taxi_rings_missed",
        [TaxiChooseDriver] = "taxi_choose_driver",
        [TaxiRequestRing] = "taxi_request_ring",
        [TaxiRequestRingEnded] = "taxi_request_ring_ended",
        [FriendRequestReceived] = "friend_request_received",
        [FriendRequestAccepted] = "friend_request_accepted",
        [TripInvite] = "trip_invite",
        [TripMemberJoined] = "trip_member_joined",
        [TripPlanUpdated] = "trip_plan_updated",
        [TripMemberRemoved] = "trip_member_removed",
        [TripDeletedForViewer] = "trip_deleted_for_viewer",
        [TripExpensesUpdated] = "trip_expenses_updated",
        [TripExpenseRequest] = "trip_expense_request",
        [TripExpenseRequestRejected] = "trip_expense_request_rejected",
        [TripSettleReminder] = "trip_settle_reminder",
        [TripPaymentSaidPaid] = "trip_payment_said_paid",
        [TripPaymentReceived] = "trip_payment_received",
        [TripPaymentWithdrawn] = "trip_payment_withdrawn",
        [TripPaymentNotReceived] = "trip_payment_not_received",
        [SocialJoinRequest] = "social_join_request",
        [SocialJoinAccepted] = "social_join_accepted",
        [SocialChatMessage] = "social_chat_message",
        [SocialTripChatMessage] = "social_trip_chat_message",
        [SocialNearbyTrips] = "social_nearby_trips",
        [SocialJoinRequestsFull] = "social_join_requests_full",
        [PlanHidden] = "plan_hidden",
        [LinkJoined] = "link_joined",
        [FriendJoined] = "friend_joined",
        [ProfileViewed] = "profile_viewed",
        [FriendRequestsWaiting] = "friend_requests_waiting",
        [JoinSeatsFull] = "join_seats_full",
        [FriendNewOuting] = "friend_new_outing",
        [TravelLevelUp] = "travel_level_up",
        [StayEditApproved] = "stay_edit_approved",
        [StayEditRejected] = "stay_edit_rejected",
        [FestivalReminder] = "festival_reminder",
        [PlanLimitsChanged] = "plan_limits_changed",
        [OwnerMorningReminder] = "owner_morning_reminder",
        [PlansStarting] = "plans_starting",
        [OwnerBookingTomorrow] = "owner_booking_tomorrow",
        [StayEnquiryRing] = "stay_enquiry_ring",
        [StayEnquiryRingEnded] = "stay_enquiry_ring_ended",
        [StayEnquiryRingMissed] = "stay_enquiry_ring_missed",
        [TripMemberLeft] = "trip_member_left",
        [PlanHiddenOwner] = "plan_hidden_owner",
        [TripHostShared] = "trip_host_shared",
        [TravellerBookingTomorrow] = "traveller_booking_tomorrow",
        [TripShortlistReminder] = "trip_shortlist_reminder",
        [StayRemovedByAdmin] = "stay_removed_by_admin",
        [TaxiRemovedByAdmin] = "taxi_removed_by_admin",
        [StayJobClosedByAdmin] = "stay_job_closed_by_admin",
        [StayJobRemovedByAdmin] = "stay_job_removed_by_admin",
        [TaxiSelectionMissed] = "taxi_selection_missed",
        [ListingReported] = "report",
        [Broadcast] = "broadcast",
        [FaceNotPassed] = "face_not_passed",
        [FaceUnderReview] = "face_under_review",
        [FaceVerified] = "face_verified",
        [FaceRejected] = "face_rejected",
        [FaceRetake] = "face_retake",
        [FaceReviewWaiting] = "face_review_waiting",
    };

    public static string ToWireValue(string type) => WireValues.TryGetValue(type, out var wire) ? wire : type;
}
