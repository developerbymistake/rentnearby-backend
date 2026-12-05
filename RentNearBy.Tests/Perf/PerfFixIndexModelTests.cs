using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Entities.TaxiRequests;
using static RentNearBy.Tests.Support.Outings.OutingModel;

namespace RentNearBy.Tests.Perf;

// FIX_PLAN 2026-12-02 section 2 (D-01..D-20): the indexes the perf audit added, reshaped or dropped.
public class PerfFixIndexModelTests
{
    private static bool HasExactIndex<T>(params string[] columns)
        => Entity<T>().GetIndexes().Any(i => Columns(i).SequenceEqual(columns));

    [Fact]
    public void D01_JoinRequests_RequesterTrip_CoversEveryStatus()
    {
        var ix = Index<TripJoinRequest>("ix_tripjoinrequests_requester_trip");
        Assert.Equal(new[] { "RequesterId", "TripId", "CreatedAt" }, Columns(ix));
        Assert.Equal(new[] { false, false, true }, Descending(ix));
        Assert.Equal(new[] { "Status", "DecidedAt" }, Include(ix));
        Assert.Null(ix.GetFilter());
        Assert.False(ix.IsUnique);
        Assert.Contains("ix_tripjoinrequests_requester", IndexNames<TripJoinRequest>());
    }

    [Fact]
    public void D02_JoinRequests_PlainTripIndex_ForTheTripCascade()
    {
        var ix = Index<TripJoinRequest>("ix_tripjoinrequests_trip");
        Assert.Equal(new[] { "TripId" }, Columns(ix));
        Assert.Null(ix.GetFilter());
        Assert.False(ix.IsUnique);
    }

    [Fact]
    public void D03_D04_ProfileViewRetention_DateIndexes()
    {
        var views = Index<ProfileView>("ix_profileviews_viewdate");
        Assert.Equal(new[] { "ViewDate" }, Columns(views));
        Assert.Null(views.GetFilter());

        var days = Index<ProfileViewDay>("ix_profileviewdays_day");
        Assert.Equal(new[] { "Day", "ViewedUserId" }, Columns(days));
        Assert.Null(days.GetFilter());
    }

    [Fact]
    public void D05_TaxiBookings_Offer_IncludesStatus()
    {
        var ix = Index<TaxiBooking>("ix_taxibookings_offer");
        Assert.Equal(new[] { "OfferId" }, Columns(ix));
        Assert.Equal(new[] { "Status" }, Include(ix));
        Assert.Null(ix.GetFilter());
        Assert.False(ix.IsUnique);
    }

    [Fact]
    public void D06_ChatRooms_TripCascadeIndex_AddedBesideTheUnchangedUniqueOne()
    {
        var ix = Index<ChatRoom>("ix_chatrooms_trip");
        Assert.Equal(new[] { "TripId" }, Columns(ix));
        Assert.Equal("\"TripId\" IS NOT NULL", ix.GetFilter());
        Assert.False(ix.IsUnique);

        var unique = Index<ChatRoom>("ux_chatrooms_trip");
        Assert.Equal(new[] { "TripId" }, Columns(unique));
        Assert.True(unique.IsUnique);
        Assert.Equal("\"Kind\" = 'T'", unique.GetFilter());
    }

    [Fact]
    public void D07_TaxiRequests_PlainTripIndex_BesideTheActiveUniqueOne()
    {
        var ix = Index<TaxiRequest>("ix_taxirequests_trip");
        Assert.Equal(new[] { "TripId" }, Columns(ix));
        Assert.Null(ix.GetFilter());
        Assert.False(ix.IsUnique);
        Assert.True(Index<TaxiRequest>("ux_taxirequests_active_trip").IsUnique);
    }

    [Fact]
    public void D08_UserNotices_JoinRequestRef()
    {
        var ix = Index<UserNotice>("ix_usernotices_joinrequest_ref");
        Assert.Equal(new[] { "RefId" }, Columns(ix));
        Assert.Equal("\"Kind\" = 'JoinRequest'", ix.GetFilter());
    }

    [Fact]
    public void D09_TripEnquiries_JourneyContext_IsPartialGinPathOps()
    {
        var ix = Index<TripEnquiry>("ix_tripenquiries_context_journey");
        Assert.Equal(new[] { "ContextJson" }, Columns(ix));
        Assert.Equal("gin", ix.GetMethod());
        Assert.Equal(new[] { "jsonb_path_ops" }, ix.GetOperators());
        Assert.Equal("\"Kind\" = 'Taxi' AND \"TripId\" IS NOT NULL AND \"Day\" IS NOT NULL", ix.GetFilter());
    }

    [Fact]
    public void D10_ChatMembers_List_TieBreakerDescending()
    {
        var ix = Index<ChatRoomMember>("ix_chatmembers_list");
        Assert.Equal(new[] { "UserId", "ListBucket", "SortAt", "RoomId" }, Columns(ix));
        Assert.Equal(new[] { false, false, true, true }, Descending(ix));
    }

    [Fact]
    public void D11_Messages_ConversationCreatedAt_HasIdTieBreaker()
    {
        var ix = Index<Message>("IX_Messages_ConversationId_CreatedAt_Id");
        Assert.Equal(new[] { "ConversationId", "CreatedAt", "Id" }, Columns(ix));
        Assert.DoesNotContain("IX_Messages_ConversationId_CreatedAt", IndexNames<Message>());
    }

    [Fact]
    public void D12_ChatRooms_PairHigh_DirectOnly()
    {
        var ix = Index<ChatRoom>("ix_chatrooms_pair_high");
        Assert.Equal(new[] { "PairHighId" }, Columns(ix));
        Assert.Equal("\"Kind\" = 'D'", ix.GetFilter());
    }

    [Fact]
    public void D13_ProfileViews_ViewedCreated_AllNewestFirst()
    {
        var ix = Index<ProfileView>("ix_profileviews_viewed_created");
        Assert.Equal(new[] { "ViewedUserId", "CreatedAt", "ViewerUserId" }, Columns(ix));
        Assert.Equal(new[] { false, true, true }, Descending(ix));
    }

    [Fact]
    public void D14_UserProfiles_DistrictPool_OpenProfilesWithTieBreaker()
    {
        var ix = Index<UserProfile>("ix_userprofiles_district");
        Assert.Equal(new[] { "LastDistrictId", "LastDistrictAt", "UserId" }, Columns(ix));
        Assert.Equal(new[] { false, true, false }, Descending(ix));
        Assert.Equal("\"LastDistrictId\" IS NOT NULL AND NOT \"IsPrivate\" AND \"GenderReviewAt\" IS NULL", ix.GetFilter());

        var nearby = Index<UserProfile>("ix_userprofiles_nearby");
        Assert.Equal(new[] { "LastDistrictId", "LastDistrictAt" }, Columns(nearby));
        Assert.Equal("\"NotifyNearbyTrips\" AND \"LastDistrictId\" IS NOT NULL", nearby.GetFilter());
    }

    [Fact]
    public void D15_TripMembers_UserStatus_TieBreakerDescending()
    {
        var ix = Index<TripMember>("ix_tripmembers_user_status");
        Assert.Equal(new[] { "UserId", "Status", "JoinedAt", "TripId" }, Columns(ix));
        Assert.Equal(new[] { false, false, true, true }, Descending(ix));
    }

    [Fact]
    public void D16_Cities_NoLoneDistrictIndex_PrefixIndexServesTheForeignKey()
    {
        Assert.False(HasExactIndex<City>("DistrictId"));
        Assert.DoesNotContain("IX_Cities_DistrictId", IndexNames<City>());
        Assert.Contains("ix_cities_district_namelower", IndexNames<City>());
    }

    [Fact]
    public void D17_Districts_NoLoneStateNameIndex()
    {
        Assert.False(HasExactIndex<District>("StateName"));
        Assert.True(HasExactIndex<District>("StateName", "Name"));
    }

    [Fact]
    public void D18_JobRoles_NoLoneDepartmentIndex()
    {
        Assert.False(HasExactIndex<JobRole>("JobDepartmentId"));
        Assert.DoesNotContain("IX_JobRoles_JobDepartmentId", IndexNames<JobRole>());
        Assert.True(HasExactIndex<JobRole>("JobDepartmentId", "Name"));
    }

    [Fact]
    public void D19_RoleChangeRequests_OnlyTheKeysetStatusIndex()
    {
        Assert.False(HasExactIndex<RoleChangeRequest>("Status", "RequestedAt"));
        var keyset = Entity<RoleChangeRequest>().GetIndexes().Single(i => Columns(i).SequenceEqual(new[] { "Status", "RequestedAt", "Id" }));
        Assert.Equal(new[] { false, true, true }, Descending(keyset));
    }

    [Fact]
    public void D20_UserProfiles_NoInterestsGinIndex()
    {
        Assert.DoesNotContain("ix_userprofiles_interests", IndexNames<UserProfile>());
        Assert.False(HasExactIndex<UserProfile>("Interests"));
    }
}
