using System.Text.RegularExpressions;

namespace RentNearBy.Tests.Friends;

// Source guards of lane BE-4: no follow stack, no old relationship table literal, no per-row relation query, no buddy
// relationship route, and the deleted files stay deleted.
public class FriendSourceGuardTests
{
    private static string Root
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
        }
    }

    private static readonly string[] LaneFiles =
    [
        "RentNearBy.Infrastructure/Services/Friends",
        "RentNearBy.Infrastructure/Services/Buddy/Be1/UserBlockService.cs",
        "RentNearBy.Infrastructure/Services/Buddy/Be1/UserReportService.cs",
        "RentNearBy.Infrastructure/Services/Social/SocialProfileService.cs",
        "RentNearBy.Infrastructure/Services/Social/SocialSql.cs",
        "RentNearBy.Infrastructure/Services/Social/SocialBlockParticipant.cs",
        "RentNearBy.Infrastructure/Services/Social/SocialDeletionParticipant.cs",
        "RentNearBy.Infrastructure/Services/Social/ProfileViewRecorder.cs",
        "RentNearBy.Infrastructure/Services/Social/ProfileViewDrainJob.cs",
        "RentNearBy.Infrastructure/Services/Social/ProfileViewReader.cs",
        "RentNearBy.Infrastructure/Services/Social/FeedbackService.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingBlockParticipant.cs",
        "RentNearBy.Infrastructure/Services/Outings/OutingDeletionParticipant.cs",
        "RentNearBy.Infrastructure/Services/Retention/Buddy/Be1RetentionRules.cs",
        "RentNearBy.Infrastructure/Services/Retention/Social/SocialRetentionRules.cs",
        "RentNearBy.Infrastructure/Services/Retention/RetentionSchedule.cs",
        "RentNearBy.Api/Handlers/Friends",
        "RentNearBy.Api/Endpoints/FriendEndpoints.cs",
        "RentNearBy.Api/Endpoints/BuddyEndpoints.cs",
        "RentNearBy.Api/Endpoints/ProfileExtrasEndpoints.cs",
        "RentNearBy.Api/Validators/Social/SocialValidators.cs",
        "RentNearBy.Core/Models/Friends",
    ];

    private static IEnumerable<(string Path, string Text)> Files()
    {
        foreach (var rel in LaneFiles)
        {
            var full = Path.Combine(Root, rel);
            if (Directory.Exists(full))
                foreach (var f in Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories)) yield return (f, File.ReadAllText(f));
            else if (File.Exists(full)) yield return (full, File.ReadAllText(full));
        }
    }

    [Theory]
    [InlineData("\"Follows\"")]
    [InlineData("\"Buddies\"")]
    [InlineData("\"BuddyRequests\"")]
    [InlineData("AcceptedFollow")]
    [InlineData("FollowStatuses")]
    [InlineData("FollowCountDirty")]
    [InlineData("BuddyRequestsHeldUntil")]
    [InlineData("BuddiesChangedAsync")]
    [InlineData("foundByUsername")]
    [InlineData("TripSlots")]
    [InlineData("SocialMonth")]
    public void Lane_files_never_name_a_removed_thing(string removed)
    {
        foreach (var (path, text) in Files())
            Assert.False(text.Contains(removed, StringComparison.Ordinal), $"{path}: {removed}");
    }

    [Fact]
    public void Relation_reads_are_never_one_query_per_row()
    {
        var perRow = new Regex(@"foreach[^\n]*\n[^\n]*(ForManyAsync|AreFriendsAsync)\(");
        foreach (var (path, text) in Files()) Assert.DoesNotMatch(perRow, text);
    }

    [Theory]
    [InlineData("RentNearBy.Infrastructure/Services/Social/FollowService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/FollowGuard.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/FollowEffectsJob.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/FollowEffectsSignal.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/MyBuddyService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/DiscoverService.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Social/DiscoverCache.cs")]
    [InlineData("RentNearBy.Api/Handlers/Social/FollowHandlers.cs")]
    [InlineData("RentNearBy.Api/Handlers/Social/DiscoverHandlers.cs")]
    [InlineData("RentNearBy.Core/Models/Social/FollowGuardModel.cs")]
    [InlineData("RentNearBy.Core/Models/Social/FollowGuardRules.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Buddy/Be1/BuddyFoundMarks.cs")]
    [InlineData("RentNearBy.Infrastructure/Services/Buddy/Be1/BuddyRequestService.cs")]
    [InlineData("RentNearBy.Api/Handlers/Buddy/Be1/BuddyHandlers.cs")]
    public void Deleted_or_moved_files_stay_gone(string rel) => Assert.False(File.Exists(Path.Combine(Root, rel)), rel);

    [Fact]
    public void Daily_cap_is_counted_in_sql_inside_the_send_statement()
    {
        var text = File.ReadAllText(Path.Combine(Root, "RentNearBy.Infrastructure/Services/Friends/FriendRequestService.cs"));
        Assert.Contains("z.\"CreatedAt\" > now() - interval '24 hours'", text);
        Assert.Contains("LockSenderAndReceiverAsync(db, callerId, toUserId, c)", text);
    }
}
