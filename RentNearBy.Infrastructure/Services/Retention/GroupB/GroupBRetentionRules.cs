using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Retention.GroupB;

// Order here is the run order; offers go before enquiries.
public sealed class GroupBRetentionRules : IRetentionRuleSource
{
    public static IReadOnlyList<RetentionRuleDefinition> Definitions { get; } =
    [
        new("OutboxMessages", RetentionGroups.TripHousekeeping, "OutboxMessages", "Id",
            """t."PublishedAt" IS NOT NULL AND t."PublishedAt" < @cutoff""",
            """t."PublishedAt" """, 3, GuardExempt: true),

        new("TripReminderRuns", RetentionGroups.TripHousekeeping, "TripReminderRuns", "RunDate",
            """t."RunDate" < @cutoffDate""",
            """t."RunDate" """, 30, GuardExempt: true),

        // The one-friend-notice-per-day keys (ix_friendpostsends_day); only the current days matter.
        new("FriendPostSends", RetentionGroups.TripHousekeeping, "FriendPostSends", "RecipientId",
            """t."DayIst" < @cutoffDate""",
            """t."DayIst" """, 7, GuardExempt: true, KeyColumns: ["RecipientId", "CreatorId", "DayIst"]),

        new("TripShortlistItems", RetentionGroups.TripHousekeeping, "TripShortlistItems", "Id",
            $"""((t."State" IN ('Closed','Booked') AND t."ClosedAt" < @cutoff) OR (t."State" = 'Sent' AND t."ClosesAt" < @cutoff)) AND {TripRetentionSql.TripNotRunning("t.\"TripId\"")}""",
            """COALESCE(t."ClosedAt", t."ClosesAt")""", 30, GuardExempt: true),

        new("TripOffers", RetentionGroups.TripEnquiries, "TripOffers", "Id",
            $"""
            t."Status" IN ('Expired','Declined','Superseded')
            AND GREATEST(t."CreatedAt", COALESCE(t."RespondedAt", t."CreatedAt")) < @cutoff
            AND EXISTS (SELECT 1 FROM "TripEnquiries" e WHERE e."Id" = t."TripEnquiryId" AND e."UpdatedAt" < @cutoff AND {TripRetentionSql.EnquiryDeletable("e")})
            """,
            """t."CreatedAt" """, 90),

        new("TripEnquiries", RetentionGroups.TripEnquiries, "TripEnquiries", "Id",
            $"""t."UpdatedAt" < @cutoff AND {TripRetentionSql.EnquiryDeletable("t")}""",
            """t."UpdatedAt" """, 90),

        new("TripEnquiryOrphans", RetentionGroups.TripEnquiries, "TripEnquiries", "Id",
            $"""t."TripId" IS NULL AND t."UpdatedAt" < @cutoff AND {TripRetentionSql.EnquiryDeletable("t")}""",
            """t."UpdatedAt" """, 180),

        // Tombstones of deleted plans and events (ix_trips_deleted): hard delete after 30 days unless a report still waits.
        new("DeletedPlans", RetentionGroups.TripHousekeeping, "Trips", "Id",
            $"""
            t."State" = '{OutingStates.Deleted}' AND t."DeletedAt" < @cutoff
            AND NOT EXISTS (SELECT 1 FROM "ListingReports" p WHERE p."Status" = 'Pending'
              AND p."ListingType" IN ('{SocialReportTypes.Plan}', '{SocialReportTypes.Event}') AND p."ListingId" = t."Id")
            """,
            """t."DeletedAt" """, OutingLimits.DeletedKeepDays),
    ];

    public IEnumerable<IRetentionRule> Create() => Definitions.Select(d => new DeclarativeRetentionRule(d));
}
