using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;

namespace RentNearBy.Infrastructure.Services.Retention.Buddy;

// Ended friend requests, 90 days after EndedAt (cooldown needs 30, the Sent list 7). Index ix_friendrequests_ended.
public sealed class Be1RetentionRules : IRetentionRuleSource
{
    public static IReadOnlyList<RetentionRuleDefinition> Definitions { get; } =
    [
        new(FriendSql.FriendRequestsTable, RetentionGroups.TripHousekeeping, FriendSql.FriendRequestsTable, "Id",
            """t."EndedAt" IS NOT NULL AND t."EndedAt" < @cutoff""", """t."EndedAt" """, BuddyLimits.EndedRequestRetentionDays),
    ];

    public IEnumerable<IRetentionRule> Create() => Definitions.Select(d => new DeclarativeRetentionRule(d));
}
