using System.Reflection;
using System.Text.RegularExpressions;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Buddy.Foundation;

namespace RentNearBy.Tests.Social;

// Contract 1.7, 3.6, 6.10: chat statements carry the membership predicate, no direct push or FCM, no await in a loop.
public class SocialSourceGuardTests
{
    private static IReadOnlyList<string> Files()
    {
        var root = BuddySources.Root();
        return new[]
            {
                Path.Combine(root, "RentNearBy.Infrastructure", "Services", "Social"),
                Path.Combine(root, "RentNearBy.Api", "Handlers", "Social"),
            }
            .Where(Directory.Exists)
            .SelectMany(f => Directory.GetFiles(f, "*.cs", SearchOption.AllDirectories))
            .ToList();
    }

    [Fact]
    public void Folders_exist() => Assert.True(Files().Count >= 10);

    [Fact]
    public void No_await_inside_a_loop_without_batch_loop()
    {
        var hits = Files().SelectMany(BuddySources.AwaitInLoops).ToList();
        Assert.True(hits.Count == 0, string.Join("\n", hits));
    }

    [Fact]
    public void No_direct_notification_event_or_fcm()
    {
        var rx = new Regex(@"new\s+NotificationEvent\b|IFcmService|IChatFcmService|NotificationEvents\.(Add|AddRange)");
        var hits = Files().Where(f => rx.IsMatch(File.ReadAllText(f))).Select(BuddySources.Rel).ToList();
        Assert.True(hits.Count == 0, string.Join("\n", hits));
    }

    // Statements without the membership predicate, each safe for its own written reason. Every other *Sql field of
    // SocialChatService that touches a chat table carries it.
    private static readonly Dictionary<string, string> NoMemberPredicate = new(StringComparer.Ordinal)
    {
        ["UnreadSql"] = "reads only the member rows of the given users (their own rows), never a room by id",
        ["InsertRoomSql"] = "creates the room before any member row exists",
        ["InsertPairMembersSql"] = "creates the two member rows of the room the caller just started (RequestedByUserId = @me)",
        ["RoomFanSql"] = "after-commit fan-out of an already stored message (send path and ChatPushSweepJob): the send authorized the sender, who may have left since; reads the live receivers of that room only",
        ["ChargedSql"] = "counts only the rooms the caller started (RequestedByUserId = @me) for the chat-start limit",
    };

    // The caller's own live member row: SocialChatService.MemberOf, or a statement on his own row ("UserId" = @me AND "LeftAt" IS NULL).
    private static readonly Regex MemberPredicate = new(@"(\w+\.)?""UserId"" = @me AND (\w+\.)?""LeftAt"" IS NULL");

    private static readonly string[] ChatTables = ["\"ChatMessages\"", "\"ChatRooms\"", "\"ChatRoomMembers\""];

    private static List<(string Name, string Sql)> SqlFields() =>
        typeof(SocialChatService).GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string) && f.Name.EndsWith("Sql", StringComparison.Ordinal))
            .Select(f => (f.Name, Sql: (string)f.GetValue(null)!))
            .ToList();

    [Fact]
    public void Member_predicate_matches_the_member_of_helper()
        => Assert.Matches(MemberPredicate, SocialChatService.MemberOf("@room"));

    // Every *Sql field is walked once: no early stop on the first failure, the report names all of them.
    [Fact]
    public void Chat_statements_carry_the_membership_predicate()
    {
        var fields = SqlFields();
        var touching = fields.Where(x => ChatTables.Any(x.Sql.Contains)).ToList();
        Assert.True(touching.Count >= 15, $"only {touching.Count} chat statements found");
        var missing = touching
            .Where(x => !NoMemberPredicate.ContainsKey(x.Name) && !MemberPredicate.IsMatch(x.Sql))
            .Select(x => x.Name)
            .ToList();
        Assert.True(missing.Count == 0, "No membership predicate with @me: " + string.Join(", ", missing));

        var names = fields.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var stale = NoMemberPredicate.Keys.Where(k => !names.Contains(k) || !touching.Any(x => x.Name == k)).ToList();
        Assert.True(stale.Count == 0, "Exception names no chat statement: " + string.Join(", ", stale));
        Assert.All(NoMemberPredicate.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));

        var charged = fields.Single(x => x.Name == "ChargedSql").Sql;
        Assert.Contains("\"RequestedByUserId\" = @me", charged);
        Assert.Contains("\"RequestedByUserId\" = @me", fields.Single(x => x.Name == "InsertPairMembersSql").Sql);
        Assert.Contains("\"UserId\" = ANY(@users)", fields.Single(x => x.Name == "UnreadSql").Sql);
    }

    [Fact]
    public void Hub_statements_recheck_the_live_seeker_role()
    {
        foreach (var name in new[] { "BumpSql", "ReadSql" })
        {
            var sql = (string)typeof(SocialChatService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert.Contains(SocialChatService.SeekerSql, sql);
        }
        Assert.Contains("\"IsActive\"", SocialChatService.SeekerSql);
        Assert.Contains(RentNearBy.Core.Models.TravellerOnly.SeekerRoleSql, SocialChatService.SeekerSql);
    }
}
