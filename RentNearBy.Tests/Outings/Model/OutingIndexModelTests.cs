using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Support.Outings;
using static RentNearBy.Tests.Support.Outings.OutingModel;

namespace RentNearBy.Tests.Outings.Model;

// The EF model IS the schema: the ONE InitialCreate is generated from it. Every index name, column order, filter, INCLUDE
// list, CHECK name and storage parameter of ARCHITECTURE section 3 is pinned here.
public class OutingIndexModelTests
{
    private const string Feed = "\"Visibility\" = 'P' AND \"State\" = 'A' AND \"LockedAt\" IS NULL AND \"HiddenByAdminAt\" IS NULL";
    private static readonly string[] FeedInclude = ["EndsAt", "JoinGender", "OwnerUserId", "MemberCount", "Seats"];
    private static readonly string[] MixedInclude =
        ["EndsAt", "JoinGender", "OwnerUserId", "MemberCount", "Seats", "Kind", "CityKey", "DateMode", "StartDate", "EndDate", "WindowUntil", "DistrictId"];

    // ------------------------------------------------------------------------------------------------------------ Trips

    [Fact]
    public void Trips_HasExactlyTheNamedIndexes()
    {
        string[] expected =
        [
            "ix_trips_active_ends", "ix_trips_compaction", "ix_trips_deleted", "ix_trips_feed_at", "ix_trips_feed_city_at",
            "ix_trips_feed_city_events", "ix_trips_feed_city_plans", "ix_trips_feed_district_events", "ix_trips_feed_district_new_events",
            "ix_trips_feed_district_rides", "ix_trips_feed_new", "ix_trips_feed_new_events", "ix_trips_feed_new_outings", "ix_trips_feed_plans",
            "ix_trips_feed_popular", "ix_trips_feed_rides", "ix_trips_feed_women", "ix_trips_friend_notify_pending", "ix_trips_friends_open", "ix_trips_locked_owner", "ix_trips_nearby_pending", "ix_trips_owner_active",
            "ix_trips_owner_client", "ix_trips_owner_created", "ix_trips_owner_list", "ix_trips_owner_past", "ix_trips_startdate",
            "ux_trips_invite_code",
        ];
        var named = IndexNames<Trip>().Where(n => n.StartsWith("ix_", StringComparison.Ordinal) || n.StartsWith("ux_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expected, named);
    }

    [Fact]
    public void DistrictForeignKey_KeepsItsPlainIndex()
    {
        var ix = Index<Trip>("IX_Trips_DistrictId");
        Assert.Equal(new[] { "DistrictId" }, Columns(ix));
        Assert.Null(ix.GetFilter());
    }

    [Fact]
    public void FeedCityPlans_IsCityThenNewest_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_city_plans");
        Assert.Equal(new[] { "CityKey", "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'P' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedPlans_IsNewestFirst_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_plans");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'P' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    // Join a Trip "All": plans and rides newest created first, index only.
    [Fact]
    public void FeedNewOutings_IsNewestFirst_PlansAndRides_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_new_outings");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" <> 'E' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedNewEvents_IsNewestFirst_EventsOnly_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_new_events");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'E' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedCityEvents_IsCityThenSoonest_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_city_events");
        Assert.Equal(new[] { "CityKey", "EventAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'E' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedDistrictNewEvents_IsDistrictThenNewest_EventsOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_district_new_events");
        Assert.Equal(new[] { "DistrictId", "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'E' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FriendsOpen_IsByOwner_NonPublicOpenRowsOnly()
    {
        var ix = Index<Trip>("ix_trips_friends_open");
        Assert.Equal(new[] { "OwnerUserId" }, Columns(ix));
        Assert.Equal("\"State\" = 'A' AND \"Visibility\" <> 'P' AND \"LockedAt\" IS NULL AND \"HiddenByAdminAt\" IS NULL", ix.GetFilter());
        Assert.Equal(new[] { "Kind", "Visibility", "FeedAt", "CreatedAt", "EventAt", "CityKey", "DistrictId", "MemberCount", "JoinGender", "EndsAt", "DateMode" },
            Include(ix));
        var pending = Index<Trip>("ix_trips_friend_notify_pending");
        Assert.Equal(new[] { "CreatedAt" }, Columns(pending));
        Assert.Equal("\"FriendsNotifiedAt\" IS NULL AND \"Visibility\" IN ('P','F')", pending.GetFilter());
    }

    [Fact]
    public void FeedWomen_IsTheWomenOnlyPlanFeed()
    {
        var ix = Index<Trip>("ix_trips_feed_women");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'P' AND \"JoinGender\" = 'F' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    // Mixed lists (plans and events by FeedAt): every residual predicate of the page statement is answered from the index.
    // A column that is a key of an index is never repeated in its INCLUDE.
    [Fact]
    public void FeedAt_IsAStoredGeneratedColumn_NeverNull()
    {
        var feedAt = Entity<Trip>().FindProperty("FeedAt")!;
        Assert.Equal(
            "COALESCE(\"EventAt\", timezone('Asia/Kolkata', \"StartDate\"::timestamp), timezone('Asia/Kolkata', \"WindowUntil\"::timestamp))",
            feedAt.GetComputedColumnSql());
        Assert.Equal(OutingFeatureModel.FeedAtSql, feedAt.GetComputedColumnSql());
        Assert.True(feedAt.GetIsStored());
        Assert.False(feedAt.IsNullable);
        Assert.Equal(ValueGenerated.OnAddOrUpdate, feedAt.ValueGenerated);
        Assert.Equal(typeof(DateTime), feedAt.ClrType);
        Assert.False(typeof(Trip).GetProperty("FeedAt")!.SetMethod!.IsPublic);
    }

    [Fact]
    public void FeedAtIndex_IsSoonestFirst_PlansAndRides_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_at");
        Assert.Equal(new[] { "FeedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" <> 'E' AND {Feed}", ix.GetFilter());
        Assert.Equal(MixedInclude, Include(ix));
    }

    [Fact]
    public void FeedCityAt_IsCityThenSoonest_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_city_at");
        Assert.Equal(new[] { "CityKey", "FeedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false, false }, Descending(ix));
        Assert.Equal(Feed, ix.GetFilter());
        Assert.Equal(MixedInclude.Where(c => c != "CityKey").ToArray(), Include(ix));
    }

    [Fact]
    public void FeedPopular_IsMostMembersFirst_OnlyPlansWithAMember()
    {
        var ix = Index<Trip>("ix_trips_feed_popular");
        Assert.Equal(new[] { "MemberCount", "FeedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'P' AND {Feed} AND \"MemberCount\" > 0", ix.GetFilter());
        Assert.Equal(MixedInclude.Where(c => c != "MemberCount").ToArray(), Include(ix));
    }

    [Fact]
    public void FeedNew_IsNewestFirst_OnlyPlansWithoutAMember()
    {
        var ix = Index<Trip>("ix_trips_feed_new");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'P' AND {Feed} AND \"MemberCount\" = 0", ix.GetFilter());
        Assert.Equal(MixedInclude.Where(c => c != "MemberCount").ToArray(), Include(ix));
    }

    [Fact]
    public void FeedDistrictEvents_IsDistrictThenSoonest_EventsOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_district_events");
        Assert.Equal(new[] { "DistrictId", "EventAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'E' AND \"DistrictId\" IS NOT NULL AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedRides_IsSoonestFirst_RidesOnly_IndexOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_rides");
        Assert.Equal(new[] { "EventAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'R' AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void FeedDistrictRides_IsDistrictThenSoonest_RidesOnly()
    {
        var ix = Index<Trip>("ix_trips_feed_district_rides");
        Assert.Equal(new[] { "DistrictId", "EventAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false, false }, Descending(ix));
        Assert.Equal($"\"Kind\" = 'R' AND \"DistrictId\" IS NOT NULL AND {Feed}", ix.GetFilter());
        Assert.Equal(FeedInclude, Include(ix));
    }

    [Fact]
    public void NoFeedIndex_RepeatsAKeyColumnInItsInclude()
    {
        foreach (var ix in Entity<Trip>().GetIndexes().Where(i => i.GetDatabaseName()!.StartsWith("ix_trips_feed_", StringComparison.Ordinal)))
            Assert.Empty(Columns(ix).Intersect(Include(ix)));
    }

    [Fact]
    public void EveryFeedIndex_SaysVisibilityPublic_NeverIsPublic()
    {
        foreach (var name in new[]
                 {
                     "ix_trips_feed_city_plans", "ix_trips_feed_plans", "ix_trips_feed_city_events", "ix_trips_feed_women", "ix_trips_nearby_pending",
                     "ix_trips_feed_at", "ix_trips_feed_city_at", "ix_trips_feed_popular", "ix_trips_feed_district_events", "ix_trips_feed_new_events",
                     "ix_trips_feed_new", "ix_trips_feed_rides", "ix_trips_feed_district_rides", "ix_trips_feed_new_outings",
                 })
        {
            var filter = Index<Trip>(name).GetFilter()!;
            Assert.Contains("\"Visibility\" = 'P'", filter);
            Assert.DoesNotContain("IsPublic", filter);
        }
    }

    [Fact]
    public void OwnerActive_ServesTheLimitCountAndTheReconcile()
    {
        var ix = Index<Trip>("ix_trips_owner_active");
        Assert.Equal(new[] { "OwnerUserId", "Kind", "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { false, false, true, true }, Descending(ix));
        Assert.Equal("\"State\" = 'A'", ix.GetFilter());
        Assert.Equal(new[] { "EndsAt", "LockedAt", "JoinGender" }, Include(ix));
    }

    [Fact]
    public void OwnerList_Past_LockedOwner()
    {
        var list = Index<Trip>("ix_trips_owner_list");
        Assert.Equal(new[] { "OwnerUserId", "CreatedAt", "Id" }, Columns(list));
        Assert.Equal(new[] { false, true, true }, Descending(list));
        Assert.Equal("\"State\" = 'A'", list.GetFilter());

        var past = Index<Trip>("ix_trips_owner_past");
        Assert.Equal(new[] { "OwnerUserId", "CompletedAt", "Id" }, Columns(past));
        Assert.Equal(new[] { false, true, true }, Descending(past));
        Assert.Equal("\"State\" = 'C'", past.GetFilter());

        var locked = Index<Trip>("ix_trips_locked_owner");
        Assert.Equal(new[] { "OwnerUserId" }, Columns(locked));
        Assert.Equal("\"LockedAt\" IS NOT NULL", locked.GetFilter());
    }

    // The create cap, account deletion, the deletion participant and the owner FK (ON DELETE SET NULL) read every state.
    [Fact]
    public void OwnerCreated_IsNotPartial()
    {
        var created = Index<Trip>("ix_trips_owner_created");
        Assert.Equal(new[] { "OwnerUserId", "CreatedAt" }, Columns(created));
        Assert.Null(created.GetFilter());
        Assert.False(created.IsUnique);
    }

    [Fact]
    public void JobIndexes()
    {
        var ends = Index<Trip>("ix_trips_active_ends");
        Assert.Equal(new[] { "EndsAt" }, Columns(ends));
        Assert.Equal("\"State\" = 'A'", ends.GetFilter());

        var compaction = Index<Trip>("ix_trips_compaction");
        Assert.Equal(new[] { "EndsAt", "Id" }, Columns(compaction));
        Assert.Equal("\"State\" = 'C' AND \"ArchivedAt\" IS NULL", compaction.GetFilter());

        var deleted = Index<Trip>("ix_trips_deleted");
        Assert.Equal(new[] { "DeletedAt" }, Columns(deleted));
        Assert.Equal("\"State\" = 'D'", deleted.GetFilter());

        var start = Index<Trip>("ix_trips_startdate");
        Assert.Equal(new[] { "StartDate" }, Columns(start));
        Assert.Equal("\"StartDate\" IS NOT NULL AND \"State\" = 'A'", start.GetFilter());

        var nearby = Index<Trip>("ix_trips_nearby_pending");
        Assert.Equal(new[] { "CreatedAt" }, Columns(nearby));
        Assert.Equal("\"Visibility\" = 'P' AND \"State\" = 'A' AND \"NearbyNotifiedAt\" IS NULL", nearby.GetFilter());
    }

    [Fact]
    public void UniqueIndexes()
    {
        var code = Index<Trip>("ux_trips_invite_code");
        Assert.True(code.IsUnique);
        Assert.Equal(new[] { "InviteCode" }, Columns(code));

        var client = Index<Trip>("ix_trips_owner_client");
        Assert.True(client.IsUnique);
        Assert.Equal(new[] { "OwnerUserId", "ClientTripId" }, Columns(client));
        Assert.Equal("\"ClientTripId\" IS NOT NULL", client.GetFilter());
    }

    [Fact]
    public void Trips_HasExactlyTheNamedChecks()
    {
        string[] expected =
        [
            "ck_trips_citykey_positive", "ck_trips_coords", "ck_trips_delete_alone", "ck_trips_event", "ck_trips_invite_uses",
            "ck_trips_joingender", "ck_trips_kind", "ck_trips_meet", "ck_trips_members", "ck_trips_owner", "ck_trips_party", "ck_trips_plan_dates",
            "ck_trips_ride", "ck_trips_seats", "ck_trips_state", "ck_trips_state_times", "ck_trips_title", "ck_trips_visibility",
        ];
        Assert.Equal(expected, CheckNames<Trip>());
    }

    [Fact]
    public void Trips_CheckSql()
    {
        Assert.Equal("\"Kind\" IN ('P', 'E', 'R')", Check<Trip>("ck_trips_kind"));
        Assert.Equal("\"State\" IN ('A', 'C', 'D')", Check<Trip>("ck_trips_state"));
        Assert.Equal("\"Visibility\" IN ('P', 'F', 'I')", Check<Trip>("ck_trips_visibility"));
        Assert.Equal("\"JoinGender\" IN ('A', 'M', 'F')", Check<Trip>("ck_trips_joingender"));
        Assert.Equal("char_length(btrim(\"Title\")) BETWEEN 3 AND 60", Check<Trip>("ck_trips_title"));
        Assert.Equal("\"Seats\" BETWEEN 1 AND 11", Check<Trip>("ck_trips_seats"));
        Assert.Equal("\"MemberCount\" >= 0 AND \"MemberCount\" <= \"Seats\"", Check<Trip>("ck_trips_members"));
        Assert.Equal("\"InviteLinkUses\" >= 0 AND \"InviteLinkUses\" <= \"Seats\"", Check<Trip>("ck_trips_invite_uses"));
        Assert.Equal("(\"Adults\" IS NULL AND \"Children\" IS NULL) OR (\"Adults\" >= 1 AND \"Children\" BETWEEN 0 AND 11 AND \"Adults\" + \"Children\" <= 12)",
            Check<Trip>("ck_trips_party"));
        Assert.Equal("\"State\" <> 'D' OR \"MemberCount\" = 0", Check<Trip>("ck_trips_delete_alone"));
        Assert.Equal("\"OwnerUserId\" IS NOT NULL OR \"State\" = 'D'", Check<Trip>("ck_trips_owner"));
        Assert.Equal("(\"State\" <> 'D' OR \"DeletedAt\" IS NOT NULL) AND (\"State\" <> 'C' OR \"CompletedAt\" IS NOT NULL)", Check<Trip>("ck_trips_state_times"));

        var plan = Check<Trip>("ck_trips_plan_dates");
        Assert.StartsWith("\"Kind\" <> 'P' OR (", plan);
        Assert.Contains("\"DateMode\" = 'X' AND \"StartDate\" IS NOT NULL AND \"EndDate\" IS NOT NULL AND \"EndDate\" - \"StartDate\" BETWEEN 0 AND 5", plan);
        Assert.Contains("\"DateMode\" = 'R' AND \"StartDate\" IS NULL AND \"EndDate\" IS NULL AND \"WindowMonths\" BETWEEN 1 AND 6 AND \"WindowUntil\" IS NOT NULL", plan);
        // A plan has no venue, or the venue of the spot it was made on.
        Assert.Contains("\"EventAt\" IS NULL AND ((\"PlaceName\" IS NULL AND \"PlaceLatitude\" IS NULL AND \"PlaceLongitude\" IS NULL)", plan);
        Assert.Contains("starts_with(\"PlaceRef\", 'spot:')", plan);

        var ev = Check<Trip>("ck_trips_event");
        Assert.StartsWith("\"Kind\" <> 'E' OR (", ev);
        Assert.Contains("\"EventAt\" IS NOT NULL AND \"PlaceName\" IS NOT NULL AND \"PlaceLatitude\" IS NOT NULL AND \"PlaceLongitude\" IS NOT NULL", ev);
        Assert.Contains("\"DateMode\" IS NULL AND \"StartDate\" IS NOT NULL AND \"EndDate\" = \"StartDate\"", ev);
        Assert.Contains("\"MeetName\" IS NOT NULL AND \"MeetLandmark\" IS NOT NULL AND \"MeetLatitude\" IS NOT NULL AND \"MeetLongitude\" IS NOT NULL", ev);

        var ride = Check<Trip>("ck_trips_ride");
        Assert.Equal(
            "\"Kind\" <> 'R' OR (\"EventAt\" IS NOT NULL AND \"DateMode\" IS NULL AND \"StartDate\" IS NOT NULL AND \"EndDate\" = \"StartDate\""
            + " AND \"WindowMonths\" IS NULL AND \"WindowUntil\" IS NULL"
            + " AND \"MeetName\" IS NOT NULL AND \"MeetLandmark\" IS NOT NULL AND \"MeetLatitude\" IS NOT NULL AND \"MeetLongitude\" IS NOT NULL"
            + " AND ((\"PlaceName\" IS NULL AND \"PlaceLatitude\" IS NULL AND \"PlaceLongitude\" IS NULL)"
            + " OR (\"PlaceName\" IS NOT NULL AND \"PlaceLatitude\" IS NOT NULL AND \"PlaceLongitude\" IS NOT NULL"
            + " AND \"PlaceRef\" IS NOT NULL AND starts_with(\"PlaceRef\", 'spot:'))))",
            ride);
        Assert.Equal(
            "\"Kind\" IN ('E', 'R') OR (\"MeetName\" IS NULL AND \"MeetDetail\" IS NULL AND \"MeetLandmark\" IS NULL AND \"MeetLatitude\" IS NULL AND \"MeetLongitude\" IS NULL)",
            Check<Trip>("ck_trips_meet"));
        var coords = Check<Trip>("ck_trips_coords");
        Assert.Contains("(\"MeetLatitude\" IS NULL OR \"MeetLatitude\" BETWEEN -90 AND 90)", coords);
        Assert.Contains("(\"MeetLongitude\" IS NULL OR \"MeetLongitude\" BETWEEN -180 AND 180)", coords);
    }

    [Fact]
    public void Trips_Columns_AreTheNewRow()
    {
        var columns = ColumnNames<Trip>();
        foreach (var gone in new[]
                 {
                     "PlanJson", "DayCount", "SpotCount", "Status", "NameChosen", "IsPublic", "PublishedAt", "PostText", "PostDays",
                     "PostWindowMonths", "PostStartMonth", "PostCityNames", "PostStateName", "PostTravelMode", "InactiveByPlan", "PausedByPlan",
                     "NotifiedAt", "NotifyNearby", "LastPublishedAt", "Location", "xmin", "CoverKey", "CancelledAt",
                 })
            Assert.DoesNotContain(gone, columns);
        string[] expected =
        [
            "Id", "OwnerUserId", "Kind", "State", "Visibility", "JoinGender", "Title", "About", "CityKey", "CityName", "StateName",
            "CityLatitude", "CityLongitude", "DistrictId", "DateMode", "StartDate", "EndDate", "WindowMonths", "WindowUntil", "EventAt",
            "PlaceName", "PlaceDetail", "PlaceRef", "PlaceLatitude", "PlaceLongitude",
            "MeetName", "MeetDetail", "MeetLandmark", "MeetLatitude", "MeetLongitude", "EndsAt", "FeedAt", "Seats", "MemberCount", "Adults",
            "Children",
            "InviteCode", "InviteCodeExpiresAt", "InviteLinkUses", "ClientTripId", "EditVersion", "PlacesVersion", "LockedAt",
            "HiddenByAdminAt", "NearbyNotifiedAt", "FriendsNotifiedAt", "CompletedAt", "DeletedAt", "CompletionCountedAt", "MutedAt", "ArchivedAt", "SummaryJson",
            "CreatedAt", "UpdatedAt",
        ];
        Assert.Equal(expected.OrderBy(c => c, StringComparer.Ordinal).ToArray(), columns.OrderBy(c => c, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Trips_ColumnTypes()
    {
        var e = Entity<Trip>();
        Assert.Equal("char(1)", e.FindProperty("Kind")!.GetColumnType());
        Assert.Equal("char(1)", e.FindProperty("State")!.GetColumnType());
        Assert.Equal("char(1)", e.FindProperty("Visibility")!.GetColumnType());
        Assert.Equal("char(1)", e.FindProperty("JoinGender")!.GetColumnType());
        Assert.Equal("char(1)", e.FindProperty("DateMode")!.GetColumnType());
        Assert.Equal(60, e.FindProperty("Title")!.GetMaxLength());
        Assert.Equal(500, e.FindProperty("About")!.GetMaxLength());
        Assert.Equal("smallint", e.FindProperty("Seats")!.GetColumnType());
        Assert.Equal("smallint", e.FindProperty("MemberCount")!.GetColumnType());
        Assert.Equal("smallint", e.FindProperty("InviteLinkUses")!.GetColumnType());
        Assert.Equal("date", e.FindProperty("StartDate")!.GetColumnType());
        Assert.Equal("date", e.FindProperty("WindowUntil")!.GetColumnType());
        Assert.Equal(120, e.FindProperty("MeetName")!.GetMaxLength());
        Assert.Equal(120, e.FindProperty("MeetDetail")!.GetMaxLength());
        Assert.Equal(120, e.FindProperty("MeetLandmark")!.GetMaxLength());
        Assert.True(e.FindProperty("MeetName")!.IsNullable);
        Assert.True(e.FindProperty("MeetLatitude")!.IsNullable);
        Assert.True(e.FindProperty("MeetLongitude")!.IsNullable);
        Assert.True(e.FindProperty("OwnerUserId")!.IsNullable);
        Assert.False(e.FindProperty("EndsAt")!.IsNullable);
        Assert.False(e.FindProperty("InviteCodeExpiresAt")!.IsNullable);
        Assert.False(e.FindProperty("Seats")!.IsNullable);
        Assert.True(e.FindProperty("LockedAt")!.IsNullable);
        Assert.True(e.FindProperty("HiddenByAdminAt")!.IsNullable);
        Assert.Equal(1, e.FindProperty("EditVersion")!.GetDefaultValue());
        Assert.Equal((short)0, e.FindProperty("MemberCount")!.GetDefaultValue());
        Assert.Equal("A", e.FindProperty("State")!.GetDefaultValue());
    }

    [Fact]
    public void Trips_OwnerForeignKey_SetsNull_SoATombstoneSurvivesItsAccount()
    {
        var fk = Entity<Trip>().GetForeignKeys().Single(f => f.Properties.Single().Name == "OwnerUserId");
        Assert.Equal(DeleteBehavior.SetNull, fk.DeleteBehavior);
        Assert.False(fk.IsRequired);
    }

    [Fact]
    public void Trips_HasNoRowVersion_NoLocationColumn_NoGistIndex_Fillfactor90()
    {
        var e = Entity<Trip>();
        Assert.Null(e.FindProperty("xmin"));
        Assert.DoesNotContain(e.GetProperties(), p => p.IsConcurrencyToken);
        Assert.Null(e.FindProperty("Location"));
        Assert.DoesNotContain(e.GetIndexes(), i => string.Equals(i.GetMethod(), "gist", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(90, StorageParameter<Trip>(StorageParameters.FillFactor));
    }

    // ------------------------------------------------------------------------------------------------------ TripPlaces

    [Fact]
    public void TripPlaces_Model()
    {
        Assert.Equal("TripPlaces", Entity<TripPlace>().GetTableName());
        var unique = Index<TripPlace>("ux_tripplaces_trip_spot");
        Assert.True(unique.IsUnique);
        Assert.Equal(new[] { "TripId", "SpotId" }, Columns(unique));
        var order = Index<TripPlace>("ix_tripplaces_trip_order");
        Assert.False(order.IsUnique);
        Assert.Equal(new[] { "TripId", "Position", "Id" }, Columns(order));
        Assert.Equal("\"Position\" BETWEEN 1 AND 60", Check<TripPlace>("ck_tripplaces_position"));
        Assert.Equal("\"DayNumber\" IS NULL OR \"DayNumber\" BETWEEN 1 AND 6", Check<TripPlace>("ck_tripplaces_day"));
        var trip = Entity<TripPlace>().GetForeignKeys().Single(f => f.Properties.Single().Name == "TripId");
        Assert.Equal(DeleteBehavior.Cascade, trip.DeleteBehavior);
        var addedBy = Entity<TripPlace>().GetForeignKeys().Single(f => f.Properties.Single().Name == "AddedByUserId");
        Assert.Equal(DeleteBehavior.SetNull, addedBy.DeleteBehavior);
    }

    // ----------------------------------------------------------------------------------------- members and join requests

    [Fact]
    public void TripMembers_Indexes()
    {
        var tripStatus = Index<TripMember>("ix_tripmembers_trip_status");
        Assert.Equal(new[] { "TripId", "Status" }, Columns(tripStatus));
        Assert.Equal(new[] { "UserId" }, Include(tripStatus));

        var userStatus = Index<TripMember>("ix_tripmembers_user_status");
        Assert.Equal(new[] { "UserId", "Status", "JoinedAt", "TripId" }, Columns(userStatus));
        Assert.Equal(new[] { false, false, true, true }, Descending(userStatus));

        var invited = Index<TripMember>("ix_tripmembers_user_invited");
        Assert.Equal(new[] { "UserId", "InvitedAt", "Id" }, Columns(invited));
        Assert.Equal(new[] { false, true, true }, Descending(invited));
        Assert.Equal("\"Status\" = 'Invited'", invited.GetFilter());

        var inviter = Index<TripMember>("ix_tripmembers_inviter_invited");
        Assert.Equal(new[] { "InvitedByUserId", "InvitedAt" }, Columns(inviter));
        Assert.Null(inviter.GetFilter());

        Assert.Contains("ix_tripmembers_user_joined", IndexNames<TripMember>());
        Assert.Contains("ux_tripmembers_trip_user", IndexNames<TripMember>());
        Assert.Contains("'Unbanned'", Check<TripMember>("ck_tripmembers_status"));
        Assert.Equal("\"JoinedVia\" IN ('Invite', 'Request', 'Link')", Check<TripMember>("ck_tripmembers_joinedvia"));
    }

    [Fact]
    public void TripJoinRequests_Model()
    {
        var columns = ColumnNames<TripJoinRequest>();
        Assert.DoesNotContain("Tier", columns);
        Assert.Contains("ViaLink", columns);
        Assert.Contains("RequesterId", columns);
        Assert.DoesNotContain("ck_tripjoinrequests_tier", CheckNames<TripJoinRequest>());
        Assert.Contains("'Closed'", Check<TripJoinRequest>("ck_tripjoinrequests_status"));
        var tripAll = Index<TripJoinRequest>("ix_tripjoinrequests_trip");
        Assert.Equal(new[] { "TripId" }, Columns(tripAll));
        Assert.Null(tripAll.GetFilter());

        var trip = Index<TripJoinRequest>("ix_tripjoinrequests_trip_waiting");
        Assert.Equal(new[] { "TripId", "CreatedAt", "Id" }, Columns(trip));
        Assert.Equal("\"Status\" = 'Waiting'", trip.GetFilter());

        var owner = Index<TripJoinRequest>("ix_tripjoinrequests_owner_waiting");
        Assert.Equal(new[] { "OwnerUserId", "CreatedAt", "Id" }, Columns(owner));
        Assert.Equal(new[] { false, true, true }, Descending(owner));
        Assert.Equal("\"Status\" = 'Waiting'", owner.GetFilter());

        var requester = Index<TripJoinRequest>("ix_tripjoinrequests_requester_waiting");
        Assert.Equal(new[] { "RequesterId" }, Columns(requester));
        Assert.Equal("\"Status\" = 'Waiting'", requester.GetFilter());

        var live = Index<TripJoinRequest>("ux_tripjoinrequests_live");
        Assert.True(live.IsUnique);
        Assert.Equal("\"Status\" = 'Waiting'", live.GetFilter());
    }

    // ------------------------------------------------------------------------------------------------------ friend tables

    [Fact]
    public void FriendRequests_KeepEveryBuddyIndexUnderItsNewName()
    {
        Assert.Equal("FriendRequests", Entity<FriendRequest>().GetTableName());
        string[] expected =
        [
            "ix_friendrequests_ended", "ix_friendrequests_from_created", "ix_friendrequests_pair_created", "ix_friendrequests_pending_expires",
            "ix_friendrequests_to", "ix_friendrequests_to_pending", "ux_friendrequests_from_client", "ux_friendrequests_pair_open",
        ];
        Assert.Equal(expected, IndexNames<FriendRequest>().Where(n => n.Contains("friendrequests", StringComparison.Ordinal)).ToArray());
        Assert.Equal(new[] { "ck_friendrequests_not_self", "ck_friendrequests_pair", "ck_friendrequests_source", "ck_friendrequests_status" },
            CheckNames<FriendRequest>());
        Assert.Equal("\"Source\" IN ('Search', 'Qr', 'Profile', 'Plan')", Check<FriendRequest>("ck_friendrequests_source"));
        Assert.StartsWith("\"Status\" IN ('Pending', ", Check<FriendRequest>("ck_friendrequests_status"));

        // The receiver cap is a prefix scan of the received-list index: no second index.
        var toPending = Index<FriendRequest>("ix_friendrequests_to_pending");
        Assert.Equal(new[] { "ToUserId", "CreatedAt", "Id" }, Columns(toPending));
        Assert.Equal(new[] { false, true, true }, Descending(toPending));
        Assert.Equal("\"Status\" = 'Pending'", toPending.GetFilter());

        var open = Index<FriendRequest>("ux_friendrequests_pair_open");
        Assert.True(open.IsUnique);
        Assert.Equal(new[] { "PairLowId", "PairHighId" }, Columns(open));
    }

    [Fact]
    public void Friendships_AreTwoRowsPerPair()
    {
        var e = Entity<Friendship>();
        Assert.Equal("Friendships", e.GetTableName());
        Assert.Equal(new[] { "UserId", "FriendUserId" }, e.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
        var created = Index<Friendship>("ix_friendships_user_created");
        Assert.Equal(new[] { "UserId", "CreatedAt", "FriendUserId" }, Columns(created));
        Assert.Equal(new[] { false, true, false }, Descending(created));
        Assert.Equal("\"UserId\" <> \"FriendUserId\"", Check<Friendship>("ck_friendships_not_self"));
        Assert.DoesNotContain("BuddyUserId", ColumnNames<Friendship>());
    }

    // --------------------------------------------------------------------------------------------------- profile and chat

    [Fact]
    public void UserProfiles_Columns()
    {
        var columns = ColumnNames<UserProfile>();
        foreach (var gone in new[]
                 {
                     "FollowerCount", "FollowingCount", "NotifyFollows", "NotifyFollowedTrips", "FollowSendTimes", "FollowBlockUntil",
                     "FollowBlockLevel", "FollowBlockLevelAt", "PublishTimes", "NotifiedPostTimes",
                 })
            Assert.DoesNotContain(gone, columns);
        foreach (var added in new[]
                 {
                     "NotifyFriends", "NotifyPlanUpdates", "NotifyProfileViews", "LastActiveDate", "FriendCount", "GenderReviewAt",
                     "ShowPlusBadge", "EventCityKey", "EventCitySetAt", "OwnDistrictId", "OwnDistrictSetAt", "NotifyNearbyTrips", "IsPrivate",
                     "NotifyMessages",
                 })
            Assert.Contains(added, columns);
        Assert.Equal("\"FriendCount\" BETWEEN 0 AND 500", Check<UserProfile>("ck_userprofiles_friendcount"));
        Assert.Equal("\"MessagePolicy\" IN ('Everyone', 'Friends')", Check<UserProfile>("ck_userprofiles_messagepolicy"));
        Assert.DoesNotContain("ck_userprofiles_followers", CheckNames<UserProfile>());
        Assert.DoesNotContain("ck_userprofiles_following", CheckNames<UserProfile>());
        var e = Entity<UserProfile>();
        Assert.Equal("date", e.FindProperty("LastActiveDate")!.GetColumnType());
        Assert.Equal(true, e.FindProperty("ShowPlusBadge")!.GetDefaultValue());
        Assert.Equal(true, e.FindProperty("NotifyPlanUpdates")!.GetDefaultValue());
        Assert.Equal(true, e.FindProperty("NotifyProfileViews")!.GetDefaultValue());
        Assert.Equal(0, e.FindProperty("FriendCount")!.GetDefaultValue());
    }

    // Recommended Travellers pools read the most recently active discoverable people of a state / of everywhere.
    [Fact]
    public void UserProfiles_PeoplePoolIndexes()
    {
        const string discoverable = "NOT \"IsPrivate\" AND \"GenderReviewAt\" IS NULL";
        var state = Index<UserProfile>("ix_userprofiles_state_active");
        Assert.Equal(new[] { "HomeStateName", "LastActiveDate", "UserId" }, Columns(state));
        Assert.Equal(new[] { false, true, false }, Descending(state));
        Assert.Equal(discoverable, state.GetFilter());

        var active = Index<UserProfile>("ix_userprofiles_active");
        Assert.Equal(new[] { "LastActiveDate", "UserId" }, Columns(active));
        Assert.Equal(new[] { true, false }, Descending(active));
        Assert.Equal(discoverable, active.GetFilter());

        Assert.DoesNotContain("ix_userprofiles_state", IndexNames<UserProfile>());

        var district = Index<UserProfile>("ix_userprofiles_district");
        Assert.Equal(new[] { "LastDistrictId", "LastDistrictAt", "UserId" }, Columns(district));
        Assert.Equal(new[] { false, true, false }, Descending(district));
        Assert.Equal("\"LastDistrictId\" IS NOT NULL AND " + discoverable, district.GetFilter());
    }

    [Fact]
    public void Users_HaveTheOneHoldColumn()
    {
        var columns = ColumnNames<User>();
        Assert.Contains("FriendRequestsHeldUntil", columns);
        Assert.DoesNotContain("BuddyRequestsHeldUntil", columns);
        Assert.Contains("IsContactVisible", columns);
    }

    [Fact]
    public void Chat_FirstLiveSeq_AndMuted()
    {
        var room = Entity<ChatRoom>().FindProperty("FirstLiveSeq")!;
        Assert.False(room.IsNullable);
        Assert.Equal(1L, room.GetDefaultValue());
        var muted = Entity<ChatRoomMember>().FindProperty("Muted")!;
        Assert.False(muted.IsNullable);
        Assert.Equal(false, muted.GetDefaultValue());
        Assert.Contains("SentCount", ColumnNames<ChatRoomMember>());
        Assert.Null(StorageParameter<ChatRoomMember>(StorageParameters.FillFactor));
    }

    [Fact]
    public void ProfileViews_Model()
    {
        var views = Entity<ProfileView>();
        Assert.Equal("ProfileViews", views.GetTableName());
        Assert.Equal(new[] { "ViewedUserId", "ViewDate", "ViewerUserId" }, views.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
        Assert.Equal("date", views.FindProperty("ViewDate")!.GetColumnType());
        var ix = Index<ProfileView>("ix_profileviews_viewed_created");
        Assert.Equal(new[] { "ViewedUserId", "CreatedAt", "ViewerUserId" }, Columns(ix));
        Assert.Equal(new[] { false, true, true }, Descending(ix));
        Assert.All(views.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior));
        Assert.Equal(2, views.GetForeignKeys().Count());

        var days = Entity<ProfileViewDay>();
        Assert.Equal("ProfileViewDays", days.GetTableName());
        Assert.Equal(new[] { "ViewedUserId", "Day" }, days.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "Count", "Day", "ViewedUserId" }, ColumnNames<ProfileViewDay>().OrderBy(c => c, StringComparer.Ordinal).ToArray());
    }

    // -------------------------------------------------------------------------------------------- admin, records, others

    [Fact]
    public void AdminAuditLog_AndAdminLockout()
    {
        var log = Entity<AdminAuditLog>();
        Assert.Equal("AdminAuditLog", log.GetTableName());
        Assert.Equal(new[] { "Action", "AdminId", "CreatedAt", "Id", "Reason", "TargetId", "TargetType" },
            ColumnNames<AdminAuditLog>().OrderBy(c => c, StringComparer.Ordinal).ToArray());
        Assert.True(log.FindProperty("AdminId")!.IsNullable);
        Assert.False(log.FindProperty("Reason")!.IsNullable);
        Assert.Equal(200, log.FindProperty("Reason")!.GetMaxLength());
        Assert.Equal("\"Action\" NOT IN ('OutingHide', 'SocialHold') OR char_length(btrim(\"Reason\")) >= 3", Check<AdminAuditLog>("ck_adminauditlog_reason"));

        var admin = Entity<Admin>();
        Assert.False(admin.FindProperty("FailedLogins")!.IsNullable);
        Assert.Equal(0, admin.FindProperty("FailedLogins")!.GetDefaultValue());
        Assert.True(admin.FindProperty("LockedUntil")!.IsNullable);
    }

    [Fact]
    public void UserFeedback_Model()
    {
        var e = Entity<UserFeedback>();
        Assert.Equal("UserFeedback", e.GetTableName());
        Assert.Equal(new[] { "AppVersion", "CreatedAt", "Id", "Text", "UserId" }, ColumnNames<UserFeedback>().OrderBy(c => c, StringComparer.Ordinal).ToArray());
        Assert.Equal(2000, e.FindProperty("Text")!.GetMaxLength());
        Assert.Equal(20, e.FindProperty("AppVersion")!.GetMaxLength());
        Assert.Equal("char_length(\"Text\") >= 10", Check<UserFeedback>("ck_userfeedback_text"));
        var ix = Index<UserFeedback>("ix_userfeedback_created");
        Assert.Equal(new[] { "CreatedAt", "Id" }, Columns(ix));
        Assert.Equal(new[] { true, true }, Descending(ix));
        Assert.Equal(DeleteBehavior.Cascade, e.GetForeignKeys().Single().DeleteBehavior);
    }

    [Fact]
    public void DeletedAccountRecords_CarryOverColumns()
    {
        var columns = ColumnNames<DeletedAccountRecord>();
        foreach (var added in new[]
                 {
                     "Gender", "BirthMonth", "BirthYear", "FriendRequestsHeldUntil", "GenderReviewAt", "BlockedByUserIds", "BannedTripIds",
                     "CreatesLast24h",
                 })
            Assert.Contains(added, columns);
        var e = Entity<DeletedAccountRecord>();
        Assert.Equal("uuid[]", e.FindProperty("BlockedByUserIds")!.GetColumnType());
        Assert.Equal("uuid[]", e.FindProperty("BannedTripIds")!.GetColumnType());
        Assert.Equal("smallint", e.FindProperty("CreatesLast24h")!.GetColumnType());
        Assert.Equal("cardinality(\"BlockedByUserIds\") <= 1000", Check<DeletedAccountRecord>("ck_deletedaccountrecords_blockers"));
        Assert.Contains("DateOfBirth", columns);
        Assert.Contains("Role", columns);
    }

    [Fact]
    public void UserPlans_DriftSweepIndex()
        => Assert.Equal(new[] { "UpdatedAt" }, Columns(Index<UserPlan>("ix_userplans_updated")));

    [Fact]
    public void TaxiRequests_AreKeyedByDates()
    {
        var columns = ColumnNames<TaxiRequest>();
        Assert.Contains("SightseeingDatesJson", columns);
        Assert.DoesNotContain("SightseeingDaysJson", columns);
        Assert.Contains("EventAt", columns);
        Assert.Equal(120, Entity<TaxiRequest>().FindProperty("DropPlaceName")!.GetMaxLength());
    }

    [Fact]
    public void TripEnquiries_OpenIndexes()
    {
        Assert.DoesNotContain("ix_tripenquiries_open_unique", IndexNames<TripEnquiry>());
        var stay = Index<TripEnquiry>("ux_tripenquiries_open_stay");
        Assert.True(stay.IsUnique);
        Assert.Equal(new[] { "TripId", "ListingId" }, Columns(stay));
        Assert.EndsWith(" AND \"Kind\" = 'Stay'", stay.GetFilter());
        Assert.StartsWith("\"Status\" IN ", stay.GetFilter());

        var taxi = Index<TripEnquiry>("ix_tripenquiries_open_taxi_unique");
        Assert.True(taxi.IsUnique);
        Assert.Equal(new[] { "TripId", "Kind", "ListingId", "CityLeg" }, Columns(taxi));
        Assert.EndsWith(" AND \"Kind\" = 'Taxi' AND \"Day\" IS NULL", taxi.GetFilter());
        Assert.Equal("ux_tripenquiries_open_stay", TripEnquiryIndexes.OpenStay);
    }

    // autovacuum_vacuum_scale_factor = 0.02 on the four tables whose rows are updated in place all day.
    [Fact]
    public void BusyTables_VacuumEarly()
    {
        Assert.Equal(0.02, StorageParameter<ChatRoomMember>(StorageParameters.VacuumScaleFactor));
        Assert.Equal(0.02, StorageParameter<UserNotice>(StorageParameters.VacuumScaleFactor));
        Assert.Equal(0.02, StorageParameter<OutboxMessage>(StorageParameters.VacuumScaleFactor));
        Assert.Equal(0.02, StorageParameter<TripJoinRequest>(StorageParameters.VacuumScaleFactor));
        Assert.Null(StorageParameter<Trip>(StorageParameters.VacuumScaleFactor));
    }

    [Fact]
    public void NoticeKinds_Check_HoldsTheNewKinds_AndNoFollowKind()
    {
        var sql = Check<UserNotice>("ck_usernotices_kind");
        foreach (var kind in new[]
                 {
                     "FriendRequest", "FriendAccepted", "PlanInvite", "PlanJoined", "MemberRemoved", "PlanUpdated", "PlanDeleted", "PlanHidden",
                     "LinkJoined", "FriendJoined", "JoinRequest", "JoinAccepted", "JoinDeclined", "NearbyPosted", "PlansStarting",
                     "PlanLimitsChanged", "ExpenseAdded", "ShareChanged", "StayEditApproved", "FestivalReminder",
                 })
            Assert.Contains($"'{kind}'", sql);
        foreach (var gone in new[]
                 {
                     "BuddyRequest", "BuddyAccepted", "NewBuddy", "FollowRequest", "NewFollower", "FollowAccepted", "FollowedPosted", "TripInvite",
                     "TripJoined", "TripRemoved", "TripDeleted",
                 })
            Assert.DoesNotContain($"'{gone}'", sql);
        Assert.True(RentNearBy.Core.Models.Buddy.NoticeKinds.All.All(k => k.Length <= Entity<UserNotice>().FindProperty("Kind")!.GetMaxLength()));
    }

    // Removed entities are absent from the model, so the generated migration cannot create them.
    [Fact]
    public void RemovedTables_AreAbsent_NewTables_ArePresent()
    {
        var tables = TableNames();
        foreach (var gone in new[] { "Follows", "FollowCountDirty", "FollowPushGroups", "Buddies", "BuddyRequests" })
            Assert.DoesNotContain(gone, tables);
        foreach (var present in new[]
                 {
                     "Trips", "TripPlaces", "TripMembers", "TripJoinRequests", "Friendships", "FriendRequests", "ProfileViews", "ProfileViewDays",
                     "AdminAuditLog", "UserFeedback", "UserProfiles", "ChatRooms", "ChatRoomMembers",
                 })
            Assert.Contains(present, tables);
        Assert.DoesNotContain(OutingModel.Model.GetEntityTypes(), e => e.ClrType.Name is "Follow" or "FollowCountDirty" or "FollowPushGroup" or "BuddyLink" or "BuddyRequest");
    }

    // The model holds no hand SQL beyond CHECK and filter text; the ONE computed column of the feature tables is Trips.FeedAt.
    [Fact]
    public void NoComputedColumns_OnTheFeatureTables_ExceptFeedAt()
    {
        foreach (var e in new[] { Entity<TripPlace>(), Entity<Friendship>(), Entity<FriendRequest>(), Entity<ProfileView>(), Entity<UserProfile>() })
            Assert.DoesNotContain(e.GetProperties(), p => p.GetComputedColumnSql() != null);
        Assert.Equal(new[] { "FeedAt" }, Entity<Trip>().GetProperties().Where(p => p.GetComputedColumnSql() != null).Select(p => p.Name).ToArray());
    }
}
