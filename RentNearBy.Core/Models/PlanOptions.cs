namespace RentNearBy.Core.Models;

// Plan feature keys are generic limits; every rule reads these, never a plan name or code.
public static class PlanFeatureKeys
{
    public const string ListingLimit = "ListingLimit";
    public const string Priority = "Priority";
    public const string Featured = "Featured";
    public const string JobsPosts = "JobsPosts";
    public const string Photos = "Photos";
    public const string RoomTypes = "RoomTypes";
    public const string Routes = "Routes";
    public const string RingWeight = "RingWeight";
    public const string CalendarEntries = "CalendarEntries";
    public const string BlockedRanges = "BlockedRanges";
    public const string UpcomingDays = "UpcomingDays";
    public const string MonthsAhead = "MonthsAhead";
    public const string MonthSummary = "MonthSummary";
    public const string Reminders = "Reminders";
    public const string SpecialPrices = "SpecialPrices";
    public const string DemandCount = "DemandCount";
    public const string StayQuotationsPerMonth = "StayQuotationsPerMonth";

    public static readonly string[] All =
    [
        ListingLimit, Priority, Featured, JobsPosts, Photos, RoomTypes, Routes, RingWeight, CalendarEntries, BlockedRanges,
        UpcomingDays, MonthsAhead, MonthSummary, Reminders, SpecialPrices, DemandCount, StayQuotationsPerMonth,
    ];

    // Keys that existed before the owner roles work: a missing stored row reads as 0. Newer keys read the Fallback value.
    public static readonly string[] Legacy = [ListingLimit, Priority, Featured, JobsPosts];
}

// Plans are scoped by listing kind; a role's feature is UserRoles.ListingKindOf(roleId).
public static class PlanFeatures
{
    // Seeker plans (Bakhli Plus) ride the same pipeline; All stays the listing kinds (rank, limits, admin listing passes).
    public const string Seeker = "Seeker";

    public static readonly string[] All = [ListingKinds.Stay, ListingKinds.Taxi];

    public static readonly string[] Purchasable = [ListingKinds.Stay, ListingKinds.Taxi, Seeker];

    public static bool IsValid(string? featureKey) => featureKey != null && Purchasable.Contains(featureKey);
}

// One billing cycle for every role: 1 month. CycleMonths stays on the rows and on the wire (always 1).
public static class PlanCycles
{
    public const short Month = 1;
    public const string InvalidMessage = "CycleMonths must be 1";

    public static readonly short[] All = [Month];

    public static bool IsValid(int months) => months == Month;

    public static int DaysOf(int months) => months == Month ? 30 : months * 30;
}

public static class PlanRules
{
    public const int MaxRemainingDays = 730;
    public const int MaxTrialDays = 30;
    public const int MaxGrantDays = 730;
    public static readonly TimeSpan OpenOrderTtl = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ReminderLead = TimeSpan.FromDays(7);
    public const int LowPriceWarningInr = 10;
    public const int NewUserWindowDays = 30;
    public const int MaxCouponCodeLength = 32;
}

public static class UserPlanSources
{
    public const string Prepaid = "Prepaid";
    public const string Subscription = "Subscription";
    public const string AdminGrant = "AdminGrant";
    public const string Trial = "Trial";
}

public static class UserPlanStatuses
{
    public const string Active = "Active";
    public const string Expired = "Expired";
    public const string Cancelled = "Cancelled";
}

public static class PurchaseIntents
{
    public const string New = "New";
    public const string Renew = "Renew";
    public const string Switch = "Switch";
    public const string AdminGrant = "AdminGrant";
}

public static class PurchaseStatuses
{
    public const string Created = "Created";
    public const string Pending = "Pending";
    public const string Paid = "Paid";
    public const string Granted = "Granted";
    public const string Failed = "Failed";
    public const string Expired = "Expired";
    public const string Refunded = "Refunded";

    public static readonly string[] Open = [Created, Pending];
}

public static class PurchaseSources
{
    public const string Verify = "Verify";
    public const string Webhook = "Webhook";
    public const string Reconcile = "Reconcile";
    public const string AdminRecheck = "AdminRecheck";
    public const string VerifyPlay = "VerifyPlay";
    public const string Restore = "Restore";
    public const string Rtdn = "Rtdn";
    public const string PlayReconcile = "PlayReconcile";
    public const string AdminRefund = "AdminRefund";
}

public static class GrantBlockedReasons
{
    public const string AmountMismatch = "AmountMismatch";
    public const string RoleMismatch = "RoleMismatch";
    public const string QuoteExpired = "QuoteExpired";
    public const string AccountMismatch = "AccountMismatch";
    public const string ProductUnknown = "ProductUnknown";
}

public static class PaymentProviders
{
    public const string Razorpay = "Razorpay";
    public const string None = "None";
    public const string Play = "Play";

    // Values an admin may pick for AppFeatureFlag.PaymentProvider.
    public static readonly string[] Selectable = [Razorpay, Play];
}

public static class CouponKinds
{
    public const string Percent = "Percent";
    public const string Flat = "Flat";
    public const string FreePlan = "FreePlan";

    public static readonly string[] All = [Percent, Flat, FreePlan];
}

public static class CouponStatuses
{
    public const string Active = "Active";
    public const string Revoked = "Revoked";
    public const string Exhausted = "Exhausted";
}

public static class CouponRedemptionStatuses
{
    public const string Reserved = "Reserved";
    public const string Consumed = "Consumed";
    public const string Released = "Released";
}

// ApiError.Type values for the plan surface.
public static class PlanErrorTypes
{
    public const string PlanNotFound = "PlanNotFound";
    public const string PlanDisabled = "PlanDisabled";
    public const string PlanPriceNotFound = "PlanPriceNotFound";
    public const string RoleMismatch = "RoleMismatch";
    public const string TabInactive = "TabInactive";
    public const string PaymentDisabled = "PaymentDisabled";
    public const string CouponInvalid = "CouponInvalid";
    public const string CouponLocked = "CouponLocked";
    public const string PurchaseNotFound = "PurchaseNotFound";
    public const string SignatureInvalid = "SignatureInvalid";
    public const string AlreadyProcessed = "AlreadyProcessed";
    public const string TrialNotAvailable = "TrialNotAvailable";
    public const string RefundNotAllowed = "RefundNotAllowed";
    public const string PurchaseInProgress = "PurchaseInProgress";
    public const string GatewayError = "GatewayError";
    public const string RenewLimitReached = "RenewLimitReached";
    public const string InvalidRequest = "InvalidRequest";
    public const string UserPlanNotFound = "UserPlanNotFound";
    public const string AlreadySubscribed = "AlreadySubscribed";
    public const string ProviderMismatch = "ProviderMismatch";
    public const string PurchaseBelongsToAnotherAccount = "PurchaseBelongsToAnotherAccount";
    public const string PlayTokenInvalid = "PlayTokenInvalid";
    public const string PlayNotConfigured = "PlayNotConfigured";
    public const string CouponKindNotAllowed = "CouponKindNotAllowed";
    public const string RevokeRefundsOnPlay = "RevokeRefundsOnPlay";
    public const string RestoreLimit = "RestoreLimit";
    public const string SubscriptionOnHold = "SubscriptionOnHold";
    public const string PlayIdExists = "PlayIdExists";
}
