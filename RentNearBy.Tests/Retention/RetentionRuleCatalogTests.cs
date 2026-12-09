using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using RentNearBy.Infrastructure.Services.Retention;

namespace RentNearBy.Tests.Retention;

// The whole rule catalog: groups A, B and C, the taxi request rules, the trip / friend / social rules and the owner rules.
public class RetentionRuleCatalogTests
{
    private static readonly string[] ExpectedNames =
    {
        "NotificationEvents", "NotificationLogs", "TripPushLogs", "DeviceTokens", "AdminDeviceTokens", "Chat",
        "OutboxMessages", "TripReminderRuns", "FriendPostSends", "TripShortlistItems", "TripOffers", "TripEnquiries", "TripEnquiryOrphans",
        "Sessions", "AdminSessions", "StayJobs", "BannerDismissals",
        "DueActions", "TaxiRequests",
        "FriendRequests", "UserNotices", "TripPaymentsEnded", "TripMemberInvites",
        "OwnerCalendarEntries", "StayBlockedRanges", "StaySpecialPrices", "FestivalReminderSent", "OwnerReminderRuns", "OwnerWeeklyStats", "TaxiDayOffs",
        "TripJoinRequests", "MessageSnapshots", "DirectChatRooms",
        "ProfileViews", "ProfileViewDays", "UserFeedback", "CloudinaryDeletionsDone",
        // Tombstones of deleted plans and events, hard deleted after 30 days.
        "DeletedPlans",
        // Trip compaction (an UPDATE of old finished trips, not a delete; dry run by default).
        "TripCompaction",
        "StayQuoteIssues",
    };

    // The one rule allowed to delete from a NeverDelete table: tombstones (State D) of Trips.
    private const string TombstoneRule = "DeletedPlans";

    // Never auto-deleted (owner list), so no declarative rule may name them as its table.
    private static readonly string[] NeverDelete =
    {
        "PlanPurchases", "PaymentEvents", "PlaySubscriptions", "UserPlans", "CouponRedemptions", "Coupons", "ListingReports",
        "TripProblemLogs", "StayListings", "TaxiListings", "Users", "UserBlocks", "RoleChangeRequests", "Roles", "Trips",
        "SavedJourneys", "DistrictBanners", "DeletedAccountRecords", "TaxiBookings", "TaxiRatings",
    };

    private static IReadOnlyList<IRetentionRule> Rules() => RetentionRuleRegistration.Discover(typeof(RetentionRunner).Assembly);

    [Fact]
    public void Exactly_the_contract_rules_exist()
        => Assert.Equal(ExpectedNames.OrderBy(x => x), Rules().Select(r => r.Name).OrderBy(x => x));

    [Fact]
    public void Names_are_unique_and_groups_known()
    {
        var rules = Rules();
        Assert.Equal(rules.Count, rules.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(rules, r => Assert.Contains(r.Group, RetentionGroups.All));
        Assert.All(rules, r => Assert.True(r.DefaultDays >= 1));
    }

    [Fact]
    public void Every_rule_has_a_config_key_in_the_checked_in_example_appsettings()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "RentNearBy.Api", "appsettings.example.json"));
        Assert.True(File.Exists(path), path);
        var keys = new ConfigurationBuilder().AddJsonFile(path).Build().GetSection("Retention:Rules").GetChildren().Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Rules(), r => Assert.Contains(r.Name, keys));
    }

    [Fact]
    public void Declarative_rules_use_only_allowed_parameters_and_keep_protection_inside()
    {
        foreach (var rule in Rules().OfType<DeclarativeRetentionRule>())
        {
            var def = rule.Definition;
            foreach (Match m in Regex.Matches(def.EligibleSql, @"@\w+"))
                Assert.Contains(m.Value, RetentionParams.Allowed);
            Assert.False(string.IsNullOrWhiteSpace(def.EligibleSql));
            if (rule.Name == TombstoneRule)
            {
                Assert.Equal("Trips", def.Table);
                Assert.Contains("t.\"State\" = 'D'", def.EligibleSql);
            }
            else
                Assert.DoesNotContain(def.Table, NeverDelete);
            Assert.Contains("(" + def.EligibleSql + ")", rule.BuildDeleteSql());
            Assert.Contains("SKIP LOCKED", rule.BuildDeleteSql());
        }
    }

    [Fact]
    public void Rules_are_scheduled_in_the_contract_order()
    {
        var names = Rules().Select(r => r.Name).OrderBy(RetentionSchedule.OrderOf).ToList();
        Assert.True(names.IndexOf("TripOffers") < names.IndexOf("TripEnquiries"));
        Assert.True(names.IndexOf("DueActions") < names.IndexOf("TaxiRequests"));
        Assert.True(names.IndexOf("TaxiRequests") < names.IndexOf("TripOffers"));
    }

    [Fact]
    public void Taxi_rules_sit_in_the_trip_enquiries_slot_with_their_defaults()
    {
        var rules = Rules().ToDictionary(r => r.Name);
        Assert.Equal(RetentionGroups.TripEnquiries, rules["DueActions"].Group);
        Assert.Equal(RetentionGroups.TripEnquiries, rules["TaxiRequests"].Group);
        Assert.Equal(14, rules["DueActions"].DefaultDays);
        Assert.Equal(90, rules["TaxiRequests"].DefaultDays);
    }

    [Fact]
    public void Exempt_rules_are_exactly_the_rolling_ones()
        => Assert.Equal(new[] { "CloudinaryDeletionsDone", "DueActions", "FriendPostSends", "OutboxMessages", "TaxiDayOffs", "TripReminderRuns", "TripShortlistItems", "UserNotices" },
            Rules().Where(r => r.GuardExempt).Select(r => r.Name).OrderBy(x => x));

    [Fact]
    public void Banner_dismissals_default_off_and_orphans_use_180_days()
    {
        var rules = Rules().ToDictionary(r => r.Name);
        Assert.False(rules["BannerDismissals"].DefaultEnabled);
        Assert.Equal(180, rules["TripEnquiryOrphans"].DefaultDays);
        Assert.Equal(3, rules["OutboxMessages"].DefaultDays);
    }
}
