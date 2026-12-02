using Microsoft.EntityFrameworkCore;
using System.Reflection;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// Visibility has THREE values (public, friends, private) and never changes after insert.
public class VisibilityModelTests
{
    [Fact]
    public void ThreeStoredValues_ThreeWireValues()
    {
        Assert.Equal(new[] { "P", "F", "I" }, OutingVisibilities.All.ToArray());
        Assert.Equal("public", OutingVisibilities.ToWire(OutingVisibilities.Public));
        Assert.Equal("friends", OutingVisibilities.ToWire(OutingVisibilities.Friends));
        Assert.Equal("private", OutingVisibilities.ToWire(OutingVisibilities.InviteOnly));
        foreach (var code in OutingVisibilities.All)
            Assert.Equal(code, OutingVisibilities.FromWire(OutingVisibilities.ToWire(code)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("P")]
    [InlineData("Public")]
    [InlineData("invite")]
    [InlineData("true")]
    public void UnknownWireValue_IsNotAVisibility(string? wire) => Assert.Null(OutingVisibilities.FromWire(wire));

    [Fact]
    public void Check_AllowsExactlyTheThreeValues()
        => Assert.Equal("\"Visibility\" IN ('P', 'F', 'I')", OutingModel.Check<Trip>("ck_trips_visibility"));

    [Fact]
    public void Column_IsChar1_Required_WithoutADefault()
    {
        var p = OutingModel.Entity<Trip>().FindProperty("Visibility")!;
        Assert.Equal("char(1)", p.GetColumnType());
        Assert.False(p.IsNullable);
        Assert.Null(p.GetDefaultValueSql());
        Assert.False(p.TryGetDefaultValue(out _));
    }

    [Fact]
    public void NoIsPublic_Anywhere()
    {
        Assert.Null(typeof(Trip).GetProperty("IsPublic"));
        Assert.DoesNotContain("IsPublic", OutingModel.ColumnNames<Trip>());
        foreach (var type in typeof(OutingCardDto).Assembly.GetTypes().Where(t => t.Namespace == typeof(OutingCardDto).Namespace))
            Assert.DoesNotContain(type.GetProperties(), p => p.Name == "IsPublic");
        Assert.NotNull(typeof(CreateTripRequest).GetProperty("Visibility"));
        Assert.NotNull(typeof(OutingCardDto).GetProperty("Visibility"));
    }

    // Immutable after insert: the edit bodies carry none of kind, visibility, joinGender, cityKey, owner.
    [Theory]
    [InlineData(typeof(UpdateTripRequest))]
    [InlineData(typeof(TravelRequest))]
    [InlineData(typeof(PutPlacesRequest))]
    public void EditBodies_HaveNoImmutableMember(Type body)
    {
        var names = body.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToList();
        foreach (var immutable in new[] { "Kind", "Visibility", "IsPublic", "JoinGender", "CityKey", "OwnerUserId", "DevicePoint" })
            Assert.DoesNotContain(immutable, names);
    }

    [Fact]
    public void UpdateTripRequest_HasExactlyTheEditableMembers()
        => Assert.Equal(new[] { "About", "EventAt", "PlaceRef", "Seats", "Title", "Version" },
            typeof(UpdateTripRequest).GetProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

    // ------------------------------------------------------------------------------------------------ SQL fragments

    [Fact]
    public void LivePublic_IsOpenAndPublicAndNotHidden()
        => Assert.Equal(
            "(t.\"State\" = 'A' AND t.\"EndsAt\" > now() AND t.\"LockedAt\" IS NULL AND t.\"Visibility\" = 'P' AND t.\"HiddenByAdminAt\" IS NULL)",
            OutingSql.LivePublic("t"));

    [Fact]
    public void DerivedTruths_HaveOneDefinitionEach()
    {
        Assert.Equal("(t.\"State\" = 'A' AND t.\"EndsAt\" > now())", OutingSql.Active("t"));
        Assert.Equal("(t.\"State\" = 'A' AND t.\"EndsAt\" > now() AND t.\"LockedAt\" IS NULL)", OutingSql.Open("t"));
        Assert.Equal("(t.\"State\" = 'A' AND t.\"LockedAt\" IS NULL AND t.\"HiddenByAdminAt\" IS NULL)", OutingSql.Writable("t"));
        Assert.Equal("(t.\"State\" <> 'D')", OutingSql.Visible("t"));
        Assert.Equal(OutingSql.Writable("x"), OutingWriteGate.Predicate("x"));
        Assert.Equal("(x.\"LockedAt\" IS NOT NULL OR x.\"HiddenByAdminAt\" IS NOT NULL OR x.\"State\" <> 'A')", OutingWriteGate.Refused("x"));
        Assert.Equal("FOR NO KEY UPDATE", OutingSql.RowLock);
    }

    // Public, OR friends-only for a friend of the owner, OR the caller is the owner, a Joined member or an invitee.
    [Fact]
    public void VisibleTo_IsTheThreeWayRule()
    {
        var sql = OutingSql.VisibleTo("t", "@me");
        Assert.StartsWith("(t.\"Visibility\" = 'P' OR (t.\"Visibility\" = 'F' AND EXISTS (SELECT 1 FROM \"Friendships\" fs", sql);
        Assert.Contains("fs.\"UserId\" = t.\"OwnerUserId\" AND fs.\"FriendUserId\" = @me", sql);
        Assert.Contains("(t.\"OwnerUserId\" = @me)", sql);
        Assert.Contains("oj.\"UserId\" = @me AND oj.\"Status\" = 'Joined'", sql);
        Assert.Contains("oi.\"UserId\" = @me AND oi.\"Status\" = 'Invited' AND oi.\"InviteExpiresAt\" > now()", sql);
        Assert.DoesNotContain("'I'", sql);
        Assert.Equal(sql.Count(c => c == '('), sql.Count(c => c == ')'));
    }

    [Fact]
    public void BlockFragments_CoverTheOwnerAndTheJoinedMembers()
    {
        var owner = OutingSql.NotBlocked("t", "@me");
        Assert.StartsWith("NOT EXISTS (SELECT 1 FROM \"UserBlocks\" ob WHERE", owner);
        Assert.Contains("ob.\"BlockerId\" = @me AND ob.\"BlockedId\" = t.\"OwnerUserId\"", owner);
        Assert.Contains("ob.\"BlockerId\" = t.\"OwnerUserId\" AND ob.\"BlockedId\" = @me", owner);

        var members = OutingSql.NoBlockWithMembers("t", "@viewer");
        Assert.StartsWith("NOT EXISTS (SELECT 1 FROM \"TripMembers\" bm JOIN \"UserBlocks\" mb", members);
        Assert.Contains("bm.\"TripId\" = t.\"Id\" AND bm.\"Status\" = 'Joined'", members);
        Assert.Contains("mb.\"BlockerId\" = @viewer AND mb.\"BlockedId\" = bm.\"UserId\"", members);
        Assert.Contains("mb.\"BlockerId\" = bm.\"UserId\" AND mb.\"BlockedId\" = @viewer", members);
    }

    // A fragment argument is an alias or a PARAMETER NAME. A value (an id, a quote, a statement) is refused.
    [Theory]
    [InlineData("11111111-1111-4111-8111-111111111111")]
    [InlineData("'x' OR 1=1")]
    [InlineData("me")]
    [InlineData("@me; DROP TABLE \"Trips\"")]
    [InlineData("@")]
    [InlineData("")]
    public void Fragments_RefuseAValueAsParameter(string value)
    {
        Assert.Throws<ArgumentException>(() => OutingSql.VisibleTo("t", value));
        Assert.Throws<ArgumentException>(() => OutingSql.NotBlocked("t", value));
        Assert.Throws<ArgumentException>(() => OutingSql.NoBlockWithMembers("t", value));
        Assert.Throws<ArgumentException>(() => OutingSql.IsOwner("t", value));
        Assert.Throws<ArgumentException>(() => FriendSql.AreFriends("@a", value));
        Assert.Throws<ArgumentException>(() => FriendSql.AreFriends(value, "@b"));
    }

    [Theory]
    [InlineData("T")]
    [InlineData("t.x")]
    [InlineData("\"Trips\"")]
    [InlineData("t; --")]
    [InlineData("")]
    public void Fragments_RefuseABadAlias(string alias)
    {
        Assert.Throws<ArgumentException>(() => OutingSql.Active(alias));
        Assert.Throws<ArgumentException>(() => OutingSql.LivePublic(alias));
        Assert.Throws<ArgumentException>(() => OutingSql.VisibleTo(alias, "@me"));
        Assert.Throws<ArgumentException>(() => OutingWriteGate.Refused(alias));
    }

    [Fact]
    public void FeedIndexFilter_IsTheStoredPartOfLivePublic()
        => Assert.Equal("\"Visibility\" = 'P' AND \"State\" = 'A' AND \"LockedAt\" IS NULL AND \"HiddenByAdminAt\" IS NULL", OutingSql.FeedIndexFilter);

    // ----------------------------------------------------------------------------------------------- access matrix

    [Theory]
    [InlineData(OutingCaller.Owner, "P", OutingRole.Owner)]
    [InlineData(OutingCaller.Joined, "I", OutingRole.Joined)]
    [InlineData(OutingCaller.Invitee, "I", OutingRole.Invitee)]
    [InlineData(OutingCaller.Friend, "P", OutingRole.Visitor)]
    [InlineData(OutingCaller.Friend, "F", OutingRole.Visitor)]
    [InlineData(OutingCaller.Friend, "I", OutingRole.None)]
    [InlineData(OutingCaller.Stranger, "P", OutingRole.Visitor)]
    [InlineData(OutingCaller.Stranger, "F", OutingRole.None)]
    [InlineData(OutingCaller.Stranger, "I", OutingRole.None)]
    public void Role_ByCallerAndVisibility(OutingCaller caller, string visibility, OutingRole expected)
        => Assert.Equal(expected, OutingAccessMatrix.RoleOf(caller, visibility));

    // A friend of the owner on a friends outing is a Visitor with canJoin: one tap joins, no request.
    [Fact]
    public void FriendsOuting_FriendJoinsDirectly_NobodyRequests()
    {
        Assert.True(OutingAccessMatrix.VisitorCanJoin(OutingVisibilities.Friends, friendOfOwner: true));
        Assert.False(OutingAccessMatrix.VisitorCanJoin(OutingVisibilities.Friends, friendOfOwner: false));
        Assert.False(OutingAccessMatrix.VisitorCanJoin(OutingVisibilities.Public, friendOfOwner: true));
        Assert.False(OutingAccessMatrix.VisitorCanJoin(OutingVisibilities.InviteOnly, friendOfOwner: true));
        Assert.True(OutingAccessMatrix.VisitorCanRequest(OutingVisibilities.Public));
        Assert.False(OutingAccessMatrix.VisitorCanRequest(OutingVisibilities.Friends));
        Assert.False(OutingAccessMatrix.VisitorCanRequest(OutingVisibilities.InviteOnly));
        Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.JoinRequest, OutingCaller.Friend, OutingVisibilities.Friends));
        Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.JoinRequest, OutingCaller.Stranger, OutingVisibilities.Friends));
        Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.JoinRequest, OutingCaller.Friend, OutingVisibilities.InviteOnly));
        Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.ReadPage, OutingCaller.Stranger, OutingVisibilities.Friends));
    }

    [Fact]
    public void Matrix_RowsOfTheArchitecture()
    {
        foreach (var v in OutingVisibilities.All)
        {
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.OwnerOnly, OutingCaller.Owner, v));
            foreach (var other in new[] { OutingCaller.Joined, OutingCaller.Invitee, OutingCaller.Friend, OutingCaller.Stranger })
                Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.OwnerOnly, other, v));
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.MemberRead, OutingCaller.Joined, v));
            Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.MemberRead, OutingCaller.Invitee, v));
            foreach (var inside in new[] { OutingCaller.Owner, OutingCaller.Joined, OutingCaller.Invitee })
                Assert.Equal(OutingAnswer.AlreadyMember, OutingAccessMatrix.Answer(OutingRouteClass.JoinRequest, inside, v));
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.InviteRow, OutingCaller.Invitee, v));
            Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.InviteRow, OutingCaller.Owner, v));
            Assert.Equal(OutingAnswer.AlreadyMember, OutingAccessMatrix.Answer(OutingRouteClass.LinkRedeem, OutingCaller.Joined, v));
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.LinkRedeem, OutingCaller.Stranger, v));
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.LinkRedeem, OutingCaller.Invitee, v));
            Assert.Equal(OutingAnswer.Allowed, OutingAccessMatrix.Answer(OutingRouteClass.Leave, OutingCaller.Joined, v));
            Assert.Equal(OutingAnswer.NotFound, OutingAccessMatrix.Answer(OutingRouteClass.Leave, OutingCaller.Owner, v));
        }
        Assert.True(OutingAccessMatrix.HiddenReadable(OutingRole.Owner));
        Assert.True(OutingAccessMatrix.HiddenReadable(OutingRole.Joined));
        Assert.False(OutingAccessMatrix.HiddenReadable(OutingRole.Invitee));
        Assert.False(OutingAccessMatrix.HiddenReadable(OutingRole.Visitor));
    }

    [Fact]
    public void MatrixRoutes_AreUniqueAndUnderTrips()
    {
        Assert.Equal(54, OutingAccessMatrix.Routes.Count);
        foreach (var route in OutingAccessMatrix.Routes.Keys)
        {
            var parts = route.Split(' ');
            Assert.Equal(2, parts.Length);
            Assert.Contains(parts[0], new[] { "GET", "POST", "PUT", "DELETE" });
            Assert.StartsWith("/trips/", parts[1]);
        }
        Assert.DoesNotContain(OutingAccessMatrix.Routes.Keys, r => r.Contains("/slots") || r.EndsWith("/invite"));
    }

    // The real route table (ApiRouteMap, as Program.cs maps it) without the /api/v1 prefix.
    private static IEnumerable<string> MappedTripRoutes()
        => RentNearBy.Tests.SeekerOnly.SeekerRouteTable.Routes.Keys
            .Select(k => k.Replace(" /api/v1/", " /", StringComparison.Ordinal))
            .Where(k => k.Split(' ')[1].StartsWith("/trips/", StringComparison.Ordinal));

    // A route that reaches one outing: by its id, or by a join request, an invite row or an invite link of it.
    private static bool ReachesOneOuting(string key)
        => System.Text.RegularExpressions.Regex.IsMatch(key,
            @"^[A-Z]+ /trips/(\{(id|tripId):guid\}|join-requests/|invites/|invite-links/)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static TheoryData<string> OutingRoutes()
    {
        var data = new TheoryData<string>();
        foreach (var key in MappedTripRoutes().Where(ReachesOneOuting).Order(StringComparer.Ordinal)) data.Add(key);
        return data;
    }

    [Theory]
    [MemberData(nameof(OutingRoutes))]
    public void Every_mapped_outing_route_has_a_matrix_row(string route)
        => Assert.True(OutingAccessMatrix.Routes.ContainsKey(route), $"{route} has no row in OutingAccessMatrix.Routes");

    [Fact]
    public void Every_matrix_row_is_a_mapped_route_pattern()
    {
        var mapped = MappedTripRoutes().ToHashSet(StringComparer.Ordinal);
        var stale = OutingAccessMatrix.Routes.Keys.Where(k => !mapped.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Matrix rows that are not mapped: " + string.Join("; ", stale));
    }
}
