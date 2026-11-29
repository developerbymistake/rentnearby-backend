using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Buddy.Be2;

// Owner issues 2026-11-29: I-3 access rules, I-4 join request refund, I-7 list card members.
public class TripCardAndAccessRulesTests
{
    [Theory]
    [InlineData(TripAccessLevel.Viewer, TripJoinedVia.Request, true)]
    [InlineData(TripAccessLevel.Viewer, TripJoinedVia.Invite, false)]
    [InlineData(TripAccessLevel.Viewer, null, false)]
    [InlineData(TripAccessLevel.Owner, TripJoinedVia.Request, false)]
    [InlineData(TripAccessLevel.Former, TripJoinedVia.Request, false)]
    public void Joined_by_request_is_a_viewer_who_came_by_a_join_request(TripAccessLevel level, string? via, bool expected)
        => Assert.Equal(expected, TripAccessRules.JoinedByRequest(level, via));

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    public void Details_lock_while_a_block_is_hidden(bool joinedByRequest, bool stay, bool taxi, bool expected)
        => Assert.Equal(expected, TripAccessRules.DetailsLocked(joinedByRequest, stay, taxi));

    [Fact]
    public void Join_request_count_gives_back_declined_and_cancelled_only()
    {
        Assert.Contains("NOT IN ('Declined', 'Cancelled')", SocialSql.JoinRequestsUsedSql);
        Assert.DoesNotContain("'Accepted'", SocialSql.JoinRequestsUsedSql);
        Assert.DoesNotContain("'Waiting'", SocialSql.JoinRequestsUsedSql);
        Assert.Contains("r.\"CreatedAt\" >= @month", SocialSql.JoinRequestsUsedSql);
    }

    [Fact]
    public void Free_plan_has_two_active_trips_and_plus_six()
    {
        Assert.Equal(2, SeekerPlanKeys.FreeDefault(SeekerPlanKeys.ActiveTrips));
        Assert.Equal(6, SeekerPlanKeys.PlusDefault(SeekerPlanKeys.ActiveTrips));
    }

    [Fact]
    public void Joined_people_is_one_grouped_statement_of_joined_members_only()
    {
        var sql = TripJoinedPeople.PageSql;
        Assert.Contains("m.\"TripId\" = ANY(@trips)", sql);
        Assert.Contains("m.\"Status\" = 'Joined'", sql);
        Assert.Contains("count(*) OVER (PARTITION BY m.\"TripId\")", sql);
        Assert.Contains("x.rn <= 3", sql);
        Assert.DoesNotContain("OwnerUserId", sql);
    }

    [Fact]
    public void Joined_people_groups_rows_per_trip_with_count_and_chips()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var u1 = Guid.NewGuid();
        var u2 = Guid.NewGuid();
        var u3 = Guid.NewGuid();
        var sets = TripJoinedPeople.Group(
        [
            new TripJoinedPeople.Row { TripId = a, UserId = u1, Name = "aman", Total = 5 },
            new TripJoinedPeople.Row { TripId = a, UserId = u2, Name = "Priya", Total = 5, PhotoUrl = "https://res.cloudinary.com/x/image/upload/v1/p.jpg" },
            new TripJoinedPeople.Row { TripId = a, UserId = u3, Name = "", Total = 5 },
            new TripJoinedPeople.Row { TripId = b, UserId = u1, Name = "Aman", Total = 1 },
        ]);
        Assert.Equal(5, sets[a].Count);
        Assert.Equal([u1, u2, u3], sets[a].People.Select(p => p.UserId));
        Assert.Equal("A", sets[a].People[0].Initial);
        Assert.Contains("g_face", sets[a].People[1].PhotoUrl);
        Assert.Equal(1, sets[b].Count);
        Assert.Equal(TripJoinedPeopleSet.None, new TripJoinedPeopleSet(0, TripJoinedPeopleSet.None.People));
    }

    [Fact]
    public void List_dtos_carry_the_card_fields_with_safe_defaults()
    {
        var summary = new TripSummaryDto();
        Assert.False(summary.IsPublicPost);
        Assert.Equal(0, summary.JoinedCount);
        Assert.Empty(summary.JoinedPeople);
        var shared = new TripSharedItemDto();
        Assert.Equal(0, shared.JoinedCount);
        Assert.Empty(shared.JoinedPeople);
        Assert.Equal(0, new TripSlotTripDto().CityKey);
    }
}
