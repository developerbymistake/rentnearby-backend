using System.Text.RegularExpressions;

namespace RentNearBy.Core.Models.Friends;

// Table names and the friend predicate as SQL text. No other file writes the two table literals.
public static partial class FriendSql
{
    public const string FriendshipsTable = "Friendships";
    public const string FriendRequestsTable = "FriendRequests";

    // Quoted, ready for raw SQL.
    public const string Friendships = "\"" + FriendshipsTable + "\"";
    public const string FriendRequests = "\"" + FriendRequestsTable + "\"";

    // A parameter name ("@me") or a qualified column (t."OwnerUserId"). Never a value.
    [GeneratedRegex("^(@[A-Za-z][A-Za-z0-9_]{0,30}|[a-z][a-z0-9_]{0,15}\\.\"[A-Za-z][A-Za-z0-9]{0,40}\")$")]
    private static partial Regex OperandRx();

    private static string Operand(string value, string name)
        => OperandRx().IsMatch(value) ? value : throw new ArgumentException("Not a parameter name or a column.", name);

    // One primary-key probe: Friendships holds two rows per pair.
    public static string AreFriends(string aParam, string bParam)
        => $"EXISTS (SELECT 1 FROM {Friendships} fs WHERE fs.\"UserId\" = {Operand(aParam, nameof(aParam))}"
           + $" AND fs.\"FriendUserId\" = {Operand(bParam, nameof(bParam))})";
}
