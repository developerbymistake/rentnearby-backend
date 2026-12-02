using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Retention.Social;

// Bakhli social (contract 1.6, 1.7, 3.7): ended join requests and message snapshots after 90 days; direct rooms with no
// message for 90 days, declined rooms after 30 days (members and messages go by cascade). Profile views after 30 days,
// feedback after 180 days.
public sealed class SocialRetentionRules : IRetentionRuleSource
{
    public static IReadOnlyList<RetentionRuleDefinition> Definitions { get; } =
    [
        new("TripJoinRequests", RetentionGroups.TripHousekeeping, "TripJoinRequests", "Id",
            """t."EndedAt" IS NOT NULL AND t."EndedAt" < @cutoff""",
            """t."EndedAt" """, (int)SocialLimits.JoinRequestsKeep.TotalDays),
        new("MessageSnapshots", RetentionGroups.Chat, "MessageSnapshots", "Id",
            """t."PurgeAt" < @now""",
            """t."PurgeAt" """, (int)SocialLimits.SnapshotKeep.TotalDays),
        new("DirectChatRooms", RetentionGroups.Chat, "ChatRooms", "Id",
            $"""t."Kind" = '{ChatKinds.Direct}' AND ((t."Status" = '{ChatRoomStatuses.Declined}' AND t."DeclinedAt" < @now - interval '{(int)SocialLimits.DeclinedRoomKeep.TotalDays} days') OR COALESCE(t."LastMessageAt", t."CreatedAt") < @cutoff)""",
            """t."CreatedAt" """, (int)SocialLimits.DirectRoomIdleKeep.TotalDays),
        // Profile views (ARCH 3.2): 30 days, both tables, batched like every rule; indexes ix_profileviews_viewdate / ix_profileviewdays_day.
        new("ProfileViews", RetentionGroups.TripHousekeeping, "ProfileViews", "ViewedUserId",
            """t."ViewDate" < @cutoffDate""", """t."ViewDate" """, OutingLimits.ProfileViewKeepDays,
            KeyColumns: ["ViewedUserId", "ViewDate", "ViewerUserId"]),
        new("ProfileViewDays", RetentionGroups.TripHousekeeping, "ProfileViewDays", "ViewedUserId",
            """t."Day" < @cutoffDate""", """t."Day" """, OutingLimits.ProfileViewKeepDays,
            KeyColumns: ["ViewedUserId", "Day"]),
        new("UserFeedback", RetentionGroups.TripHousekeeping, "UserFeedback", "Id",
            """t."CreatedAt" < @cutoff""", """t."CreatedAt" """, OutingLimits.FeedbackKeepDays),
    ];

    public IEnumerable<IRetentionRule> Create() => Definitions.Select(d => new DeclarativeRetentionRule(d));
}
