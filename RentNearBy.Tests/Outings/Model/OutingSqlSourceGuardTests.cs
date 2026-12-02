using System.Text.RegularExpressions;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// Source guards of the feature's SQL. A folder that does not exist yet (its lane has not run) has no files and passes.
public partial class OutingSqlSourceGuardTests
{
    private static readonly string[][] GuardedFolders =
    [
        ["RentNearBy.Infrastructure", "Services", "Outings"],
        ["RentNearBy.Infrastructure", "Services", "Friends"],
        ["RentNearBy.Infrastructure", "Services", "Requests"],
    ];

    // An interpolated string handed straight to a raw SQL call: the hole would be string-built SQL.
    [GeneratedRegex(@"(SqlQueryRaw\s*(<[^(]*>)?|ExecuteSqlRawAsync|ExecuteSqlRaw|FromSqlRaw)\s*\(\s*\$")]
    private static partial Regex RawInterpolationRx();

    // A local SQL string built from an interpolated literal inside a method body (a readonly or const field is allowed).
    [GeneratedRegex(@"(?<!readonly\s)(?<!const\s)\b(var|string)\s+\w*[sS]ql\w*\s*=\s*\$")]
    private static partial Regex LocalInterpolatedSqlRx();

    [GeneratedRegex(@"FOR UPDATE", RegexOptions.IgnoreCase)]
    private static partial Regex ForUpdateRx();

    private static IEnumerable<(string Path, string Text)> Guarded()
        => GuardedFolders.SelectMany(f => OutingModel.Sources(f));

    [Fact]
    public void NoInterpolatedString_IsPassedToARawSqlCall()
    {
        foreach (var (path, text) in Guarded())
        {
            Assert.False(RawInterpolationRx().IsMatch(text), $"{path}: interpolated string passed to a raw SQL call");
            Assert.False(LocalInterpolatedSqlRx().IsMatch(text), $"{path}: SQL built from a local interpolated string");
        }
    }

    // SQL text of these services lives in static readonly / const fields made of constants and OutingSql / FriendSql fragments.
    [Fact]
    public void Detector_CatchesTheForbiddenShapes_AndAllowsConstantFields()
    {
        Assert.Matches(RawInterpolationRx(), "db.Database.SqlQueryRaw<Row>($\"SELECT 1 WHERE x = {id}\")");
        Assert.Matches(RawInterpolationRx(), "await db.Database.ExecuteSqlRawAsync($\"\"\"UPDATE t SET a = {a}\"\"\", ct)");
        Assert.Matches(RawInterpolationRx(), "db.Set<Trip>().FromSqlRaw( $@\"SELECT {x}\")");
        Assert.Matches(RawInterpolationRx(), "db.Database.SqlQueryRaw<Dictionary<string, int>>($\"SELECT {x}\")");
        Assert.Matches(LocalInterpolatedSqlRx(), "string pageSql = $\"\"\"SELECT {me}\"\"\";");
        Assert.Matches(LocalInterpolatedSqlRx(), "var sql = $\"SELECT {me}\";");
        Assert.DoesNotMatch(RawInterpolationRx(), "db.Database.SqlQueryRaw<Row>(PageSql, Uuid(\"me\", me))");
        Assert.DoesNotMatch(RawInterpolationRx(), "db.Database.ExecuteSqlInterpolatedAsync($\"UPDATE t SET a = {a}\")");
        Assert.DoesNotMatch(LocalInterpolatedSqlRx(), "private static readonly string PageSql = $\"\"\"SELECT 1 WHERE {OutingSql.LivePublic(\"t\")}\"\"\";");
    }

    // Buddy files whose row locks sit on parent rows of child inserts (TripMembers is the parent of payments and shares).
    private static readonly string[] BuddyRowLockFiles = ["BuddyLocks.cs", "TripInviteExpiryJob.cs"];

    // Child inserts take FOR KEY SHARE on the parent row; FOR UPDATE would block them.
    [Fact]
    public void RowLocks_AreNoKeyUpdate_InTheFeatureServices_AndInBuddyLocks()
    {
        var buddy = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Buddy")
            .Where(f => BuddyRowLockFiles.Any(n => f.Path.EndsWith(Path.DirectorySeparatorChar + n, StringComparison.Ordinal))).ToList();
        Assert.Equal(BuddyRowLockFiles.Length, buddy.Count);
        var files = Guarded().Concat(buddy);
        foreach (var (path, text) in files)
            Assert.False(ForUpdateRx().IsMatch(text.Replace("FOR NO KEY UPDATE", string.Empty, StringComparison.OrdinalIgnoreCase)), $"{path}: FOR UPDATE without NO KEY");
    }

    // A reference to the Trips table in SQL text (raw string or escaped C# string), with its alias when it has one.
    [GeneratedRegex("""(?:FROM|JOIN|UPDATE|INTO)\s+\\?"Trips\\?"(?:\s+(?:AS\s+)?(?<a>(?!(?:WHERE|JOIN|ON|LEFT|INNER|ORDER|GROUP|LIMIT|FOR|SET|USING|AND|OR)\b)[A-Za-z_]\w*))?""", RegexOptions.IgnoreCase)]
    private static partial Regex TripsRefRx();

    [GeneratedRegex(@"FOR\s+(?<nk>NO\s+KEY\s+)?UPDATE(?:\s+OF\s+(?<of>\w+))?", RegexOptions.IgnoreCase)]
    private static partial Regex LockClauseRx();

    private static IEnumerable<(string Path, string Text)> Production()
        => OutingModel.Sources("RentNearBy.Infrastructure").Concat(OutingModel.Sources("RentNearBy.Api"))
            .Where(f => !f.Path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    // Every statement (C# text between two ';') that names "Trips", with the Trips alias.
    private static IEnumerable<(int Line, string? Alias, string Statement)> TripsStatements(string text)
    {
        foreach (Match m in TripsRefRx().Matches(text))
        {
            var start = text.LastIndexOf(';', m.Index) + 1;
            var end = text.IndexOf(';', m.Index + m.Length);
            var alias = m.Groups["a"].Success ? m.Groups["a"].Value : null;
            yield return (text[..m.Index].Count(c => c == '\n') + 1, alias, text[start..(end < 0 ? text.Length : end)]);
        }
    }

    // Plain FOR UPDATE on the Trips row (no OF, or OF its alias) blocks every child insert (members, payments, requests).
    internal static IEnumerable<string> TripsRowLocksWithoutNoKey(string text)
    {
        foreach (var (line, alias, statement) in TripsStatements(text))
            foreach (Match l in LockClauseRx().Matches(statement))
                if (!l.Groups["nk"].Success && (!l.Groups["of"].Success || l.Groups["of"].Value == alias))
                    yield return $"line {line}: {l.Value}";
    }

    [Fact]
    public void EveryProductionStatement_ThatLocksTrips_UsesNoKeyUpdate()
    {
        var found = Production().SelectMany(f => TripsRowLocksWithoutNoKey(f.Text).Select(hit => $"{f.Path} {hit}")).ToList();
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Fact]
    public void TripsLockDetector_CatchesPlainForUpdate_AndAllowsOtherTables()
    {
        Assert.NotEmpty(TripsRowLocksWithoutNoKey("const string A = \"\"\"\n SELECT t.\"Title\" FROM \"Trips\" t WHERE t.\"Id\" = @trip\n FOR UPDATE OF t\n \"\"\";"));
        Assert.NotEmpty(TripsRowLocksWithoutNoKey("const string A = \"SELECT 1 FROM \\\"Trips\\\" WHERE \\\"Id\\\" = @id FOR UPDATE\";"));
        Assert.Empty(TripsRowLocksWithoutNoKey("const string A = \"SELECT 1 FROM \\\"Trips\\\" WHERE \\\"Id\\\" = @id FOR NO KEY UPDATE\";"));
        Assert.Empty(TripsRowLocksWithoutNoKey("const string A = \"\"\"\n SELECT r.\"Id\" FROM \"TaxiRequests\" r JOIN \"Trips\" t ON t.\"Id\" = r.\"TripId\" FOR UPDATE OF r\n \"\"\";"));
        Assert.Empty(TripsRowLocksWithoutNoKey("const string A = \"SELECT 1 FROM \\\"Users\\\" WHERE \\\"Id\\\" = @u FOR UPDATE\";"));
    }

    // Columns the Trips table no longer has (ARCHITECTURE 3.1 "Removed"): no raw SQL that names "Trips" reads them through its alias,
    // as "Trips"."X", or in an UPDATE / INSERT of Trips.
    internal static IEnumerable<string> RemovedTripColumns(string text)
    {
        const string removed = "(Status|DayCount|SpotCount|IsPublic|PlanJson|Location)";
        foreach (var (line, alias, statement) in TripsStatements(text))
        {
            if (alias is not null)
                foreach (Match c in Regex.Matches(statement, $@"(?<![\w]){Regex.Escape(alias)}\.\\?""{removed}\\?"""))
                    yield return $"line {line}: {c.Value}";
            foreach (Match c in Regex.Matches(statement, $@"\\?""Trips\\?""\.\\?""{removed}\\?"""))
                yield return $"line {line}: {c.Value}";
        }
    }

    [Fact]
    public void NoRawSqlOnTrips_NamesARemovedColumn()
    {
        var found = Production().SelectMany(f => RemovedTripColumns(f.Text).Select(hit => $"{f.Path} {hit}")).ToList();
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Fact]
    public void RemovedTripColumnDetector_CatchesAliasAndQualifiedReads()
    {
        Assert.NotEmpty(RemovedTripColumns("const string A = \"\"\"\n SELECT 1 FROM \"Trips\" t WHERE t.\"Status\" <> 'Completed'\n \"\"\";"));
        Assert.NotEmpty(RemovedTripColumns("const string A = \"EXISTS (SELECT 1 FROM \\\"Trips\\\" tr WHERE tr.\\\"DayCount\\\" > 0)\";"));
        Assert.NotEmpty(RemovedTripColumns("const string A = \"SELECT \\\"Trips\\\".\\\"PlanJson\\\" FROM \\\"Trips\\\" WHERE 1 = 1\";"));
        Assert.Empty(RemovedTripColumns("const string A = \"\"\"\n SELECT 1 FROM \"TripEnquiries\" e JOIN \"Trips\" t ON t.\"Id\" = e.\"TripId\" WHERE e.\"Status\" = 'Asked' AND t.\"State\" = 'A'\n \"\"\";"));
    }

    // VR2-03: the invite code is rotated by ONE statement, owned by the invite link service (owner rotate and rotate after remove).
    [Fact]
    public void InviteCode_IsRotatedInOnePlace_TheInviteLinkService()
    {
        var hits = Production().Where(f => Regex.IsMatch(f.Text, @"\\?""InviteCode\\?""\s*=\s*gen_random_uuid\(\)")).Select(f => Path.GetFileName(f.Path)).ToList();
        Assert.Equal(["OutingInviteLinkService.cs"], hits);
    }

    [Fact]
    public void BuddyLocks_LockTripRows_WithNoKeyUpdate()
    {
        var locks = OutingModel.Sources("RentNearBy.Infrastructure", "Services", "Buddy").Single(f => f.Path.EndsWith("BuddyLocks.cs", StringComparison.Ordinal));
        Assert.Equal(3, Regex.Matches(locks.Text, "FOR NO KEY UPDATE").Count);
    }

    // Kind, Visibility, JoinGender and CityKey are written once at insert: no UPDATE of Trips in the feature services names them.
    [Fact]
    public void NoUpdateOfTrips_SetsAnImmutableColumn()
    {
        var set = new Regex("UPDATE\\s+\"Trips\"[^;]*?SET(?<body>[^;]*?)(WHERE|RETURNING|\"\"\"|$)", RegexOptions.Singleline);
        foreach (var (path, text) in Guarded())
            foreach (Match m in set.Matches(text))
                foreach (var column in new[] { "\"Kind\" =", "\"Visibility\" =", "\"JoinGender\" =", "\"CityKey\" =" })
                    Assert.False(m.Groups["body"].Value.Contains(column, StringComparison.Ordinal), $"{path}: UPDATE of Trips sets {column}");
    }

    // The feature never reads the deleted follow graph, the old slot counter or the old relationship tables.
    [Theory]
    [InlineData("\"Follows\"")]
    [InlineData("\"Buddies\"")]
    [InlineData("\"BuddyRequests\"")]
    [InlineData("TripSlots")]
    [InlineData("PlanJson")]
    [InlineData("\"IsPublic\"")]
    [InlineData("InactiveByPlan")]
    public void FeatureServices_NeverNameRemovedThings(string removed)
    {
        foreach (var (path, text) in Guarded())
            Assert.False(text.Contains(removed, StringComparison.Ordinal), $"{path}: {removed}");
    }
}
