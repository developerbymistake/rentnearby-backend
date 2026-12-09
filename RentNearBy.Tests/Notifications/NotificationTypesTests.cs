namespace RentNearBy.Tests.Notifications;

public class NotificationTypesTests
{
    [Theory]
    [InlineData(NotificationTypes.RoleRequestApproved, "role_request_approved")]
    [InlineData(NotificationTypes.RoleRequestRejected, "role_request_rejected")]
    [InlineData(NotificationTypes.StayApproved, "stay_approved")]
    [InlineData(NotificationTypes.StayRejected, "stay_rejected")]
    [InlineData(NotificationTypes.TaxiApproved, "taxi_approved")]
    [InlineData(NotificationTypes.TaxiRejected, "taxi_rejected")]
    [InlineData(NotificationTypes.PlanActivated, "plan_activated")]
    [InlineData(NotificationTypes.PlanExpiring, "plan_expiring")]
    [InlineData(NotificationTypes.PlanExpired, "plan_expired")]
    [InlineData(NotificationTypes.PlanRenewed, "plan_renewed")]
    [InlineData(NotificationTypes.PlanPaymentIssue, "plan_payment_issue")]
    [InlineData(NotificationTypes.PlanOnHold, "plan_on_hold")]
    [InlineData(NotificationTypes.PlanPaused, "plan_paused")]
    [InlineData(NotificationTypes.PlanCarryOverActivated, "plan_carry_over_activated")]
    [InlineData(NotificationTypes.StayJobPosted, "stay_job_posted")]
    [InlineData(NotificationTypes.PlanPurchased, "plan_purchased")]
    [InlineData(NotificationTypes.PlanChargebackReview, "plan_chargeback_review")]
    [InlineData(NotificationTypes.FeedbackReceived, "feedback_received")]
    [InlineData(NotificationTypes.TaxiDriverAccepted, "taxi_driver_accepted")]
    [InlineData(NotificationTypes.TaxiSelectionLapsed, "taxi_selection_lapsed")]
    [InlineData(NotificationTypes.TaxiBooked, "taxi_booked")]
    [InlineData(NotificationTypes.TaxiRequestEnded, "taxi_request_ended")]
    [InlineData(NotificationTypes.TaxiDriverWithdrew, "taxi_driver_withdrew")]
    [InlineData(NotificationTypes.TaxiRateDriver, "taxi_rate_driver")]
    [InlineData(NotificationTypes.TaxiTripEnded, "taxi_trip_ended")]
    [InlineData(NotificationTypes.TaxiSelected, "taxi_selected")]
    [InlineData(NotificationTypes.TaxiNotSelected, "taxi_not_selected")]
    [InlineData(NotificationTypes.TaxiRequestClosed, "taxi_request_closed")]
    [InlineData(NotificationTypes.TaxiBookingCancelled, "taxi_booking_cancelled")]
    [InlineData(NotificationTypes.TaxiRingsMissed, "taxi_rings_missed")]
    [InlineData(NotificationTypes.TaxiChooseDriver, "taxi_choose_driver")]
    [InlineData(NotificationTypes.TaxiRequestRing, "taxi_request_ring")]
    [InlineData(NotificationTypes.TaxiRequestRingEnded, "taxi_request_ring_ended")]
    [InlineData(NotificationTypes.OwnerBookingTomorrow, "owner_booking_tomorrow")]
    [InlineData(NotificationTypes.TripMemberLeft, "trip_member_left")]
    [InlineData(NotificationTypes.PlanHiddenOwner, "plan_hidden_owner")]
    [InlineData(NotificationTypes.TripHostShared, "trip_host_shared")]
    [InlineData(NotificationTypes.TravellerBookingTomorrow, "traveller_booking_tomorrow")]
    [InlineData(NotificationTypes.TripShortlistReminder, "trip_shortlist_reminder")]
    [InlineData(NotificationTypes.StayRemovedByAdmin, "stay_removed_by_admin")]
    [InlineData(NotificationTypes.TaxiRemovedByAdmin, "taxi_removed_by_admin")]
    [InlineData(NotificationTypes.StayJobClosedByAdmin, "stay_job_closed_by_admin")]
    [InlineData(NotificationTypes.StayJobRemovedByAdmin, "stay_job_removed_by_admin")]
    [InlineData(NotificationTypes.TaxiSelectionMissed, "taxi_selection_missed")]
    [InlineData(NotificationTypes.ListingReported, "report")]
    [InlineData(NotificationTypes.Broadcast, "broadcast")]
    [InlineData(NotificationTypes.FaceNotPassed, "face_not_passed")]
    [InlineData(NotificationTypes.FaceUnderReview, "face_under_review")]
    [InlineData(NotificationTypes.FaceVerified, "face_verified")]
    [InlineData(NotificationTypes.FaceRejected, "face_rejected")]
    [InlineData(NotificationTypes.FaceRetake, "face_retake")]
    [InlineData(NotificationTypes.FaceReviewWaiting, "face_review_waiting")]
    public void ToWireValue_KnownType_SnakeValue(string type, string expected)
        => Assert.Equal(expected, NotificationTypes.ToWireValue(type));

    [Theory]
    [InlineData("SomethingNew")]
    [InlineData("")]
    public void ToWireValue_UnknownType_Unchanged(string type)
        => Assert.Equal(type, NotificationTypes.ToWireValue(type));

    [Fact]
    public void Every_type_constant_has_its_own_wire_value()
    {
        var types = typeof(NotificationTypes).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!).ToArray();
        Assert.All(types, t => Assert.NotEqual(t, NotificationTypes.ToWireValue(t)));
        Assert.Equal(types.Length, types.Select(NotificationTypes.ToWireValue).Distinct().Count());
    }

    // TaxiApproved, TaxiRejected and TaxiRemovedByAdmin are listing notices, not taxi request notices.
    [Fact]
    public void Taxi_request_types_are_the_fourteen_notices_plus_ring_and_ring_end()
    {
        var names = typeof(NotificationTypes).GetFields().Where(f => f.IsLiteral && f.Name.StartsWith("Taxi") && f.Name is not ("TaxiApproved" or "TaxiRejected" or "TaxiRemovedByAdmin")).Select(f => f.Name).ToArray();
        Assert.Equal(16, names.Length);
        Assert.All(names, n => Assert.Equal(n, (string)typeof(NotificationTypes).GetField(n)!.GetRawConstantValue()!));
    }
}
