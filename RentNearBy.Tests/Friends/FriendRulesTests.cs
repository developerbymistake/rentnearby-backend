using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Friends;

// Every transition of the pair state (06 section 3.1), as the caller sees it. Computed, never stored.
public class FriendRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Me = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Him = Guid.Parse("55555555-5555-4555-8555-555555555555");

    private static FriendRequestFacts Mine(string status, int createdDaysAgo = 1, bool blockedSender = false)
    {
        var created = Now.AddDays(-createdDaysAgo);
        return new FriendRequestFacts(Guid.NewGuid(), Me, status, created, created + FriendLimits.RequestExpiry, blockedSender);
    }

    [Theory]
    [InlineData("Bakhli#29583047", "Bakhli#29583047")]
    [InlineData("  bakhli#29583047 ", "Bakhli#29583047")]
    [InlineData("BAKHLI#29583047", "Bakhli#29583047")]
    [InlineData("Bakhli#09583047", null)]
    [InlineData("Bakhli#2958304", null)]
    [InlineData("Bakhli29583047", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeFind_accepts_only_exact_usernames(string? query, string? expected)
        => Assert.Equal(expected, FriendRules.NormalizeFind(query));

    [Fact]
    public void Impossible_username_is_never_a_real_one() => Assert.Null(FriendRules.NormalizeFind(FriendRules.ImpossibleUsername));

    [Fact]
    public void Self_wins() => Assert.Equal(FriendStates.Self, FriendRules.Relation(Me, Me, true, null, null, Now).State);

    [Fact]
    public void Friends_beat_every_request_row()
        => Assert.Equal(FriendStates.Friends, FriendRules.Relation(Me, Him, true, Mine(FriendRequestStatuses.Accepted), Guid.NewGuid(), Now).State);

    [Fact]
    public void None_without_history() => Assert.Equal(FriendStates.None, FriendRules.Relation(Me, Him, false, null, null, Now).State);

    [Fact]
    public void Requested_carries_my_request_id()
    {
        var mine = Mine(FriendRequestStatuses.Pending);
        var r = FriendRules.Relation(Me, Him, false, mine, null, Now);
        Assert.Equal(FriendStates.Requested, r.State);
        Assert.Equal(mine.Id, r.RequestId);
        Assert.Null(r.AvailableAt);
    }

    [Theory]
    [InlineData(FriendRequestStatuses.Declined, false)]
    [InlineData(FriendRequestStatuses.ClosedByBlock, true)]
    public void A_silent_end_still_reads_requested_before_expiry(string status, bool blockedSender)
        => Assert.Equal(FriendStates.Requested, FriendRules.Relation(Me, Him, false, Mine(status, 3, blockedSender), null, Now).State);

    [Fact]
    public void Received_when_he_asked_me()
    {
        var theirs = Guid.NewGuid();
        var r = FriendRules.Relation(Me, Him, false, null, theirs, Now);
        Assert.Equal(FriendStates.Received, r.State);
        Assert.Equal(theirs, r.RequestId);
    }

    [Theory]
    [InlineData(FriendRequestStatuses.Cancelled)]
    [InlineData(FriendRequestStatuses.Expired)]
    [InlineData(FriendRequestStatuses.Declined)]
    public void Ended_request_cools_down_30_days_from_created_with_availableAt(string status)
    {
        var mine = Mine(status, createdDaysAgo: 20);
        var r = FriendRules.Relation(Me, Him, false, mine, null, Now);
        Assert.Equal(FriendStates.Cooldown, r.State);
        Assert.Equal(mine.CreatedAt + FriendLimits.ResendCooldown, r.AvailableAt);
    }

    [Fact]
    public void Cooldown_ends_after_30_days()
        => Assert.Equal(FriendStates.None, FriendRules.Relation(Me, Him, false, Mine(FriendRequestStatuses.Cancelled, 31), null, Now).State);

    [Theory]
    [InlineData(FriendRequestStatuses.Accepted)]
    [InlineData(FriendRequestStatuses.ClosedByDeletion)]
    public void Accepted_and_deletion_closed_never_cool_down(string status)
    {
        Assert.False(FriendRules.InCooldown(Mine(status, 2), Now));
        Assert.Null(FriendRules.CooldownUntil(Mine(status, 2), Now));
    }

    [Fact]
    public void A_waiting_request_is_not_a_cooldown() => Assert.False(FriendRules.InCooldown(Mine(FriendRequestStatuses.Pending), Now));

    [Fact]
    public void Sent_state_waits_until_expiry_then_ends()
    {
        Assert.Equal(FriendSentStates.Waiting, FriendRules.SentState(Now.AddMinutes(1), Now));
        Assert.Equal(FriendSentStates.Ended, FriendRules.SentState(Now, Now));
    }

    [Fact]
    public void Ended_sent_rows_show_7_days_after_expiry_and_never_reveal_a_decline()
    {
        Assert.True(FriendRules.ShownInSent(FriendRequestStatuses.Declined, false, Now.AddDays(1), Now));
        Assert.True(FriendRules.ShownInSent(FriendRequestStatuses.Expired, false, Now.AddDays(-6), Now));
        Assert.False(FriendRules.ShownInSent(FriendRequestStatuses.Expired, false, Now.AddDays(-8), Now));
        Assert.False(FriendRules.ShownInSent(FriendRequestStatuses.Accepted, false, Now.AddDays(1), Now));
        Assert.False(FriendRules.ShownInSent(FriendRequestStatuses.ClosedByBlock, false, Now.AddDays(1), Now));
    }

    [Fact]
    public void Hold_is_null_or_inside_365_days()
    {
        Assert.True(FriendRules.IsValidHold(null, Now));
        Assert.True(FriendRules.IsValidHold(Now.AddDays(10), Now));
        Assert.False(FriendRules.IsValidHold(Now.AddDays(-1), Now));
        Assert.False(FriendRules.IsValidHold(Now.AddDays(366), Now));
    }

    [Fact]
    public void Report_note_is_kept_only_for_Other()
    {
        Assert.Equal("spam text", FriendRules.ReportDetails(FriendRules.UserReasonOtherId, "  spam text "));
        Assert.Equal(string.Empty, FriendRules.ReportDetails(Guid.NewGuid(), "spam text"));
    }

    [Fact]
    public void Source_wire_words_map_to_stored_values()
    {
        Assert.Equal(FriendRequestSources.Profile, FriendRequestSources.FromWire("profile"));
        Assert.Equal(FriendRequestSources.Plan, FriendRequestSources.FromWire("plan"));
        Assert.Null(FriendRequestSources.FromWire("Profile"));
        Assert.Null(FriendRequestSources.FromWire("follow"));
    }

    [Fact]
    public void New_account_gets_at_most_three_requests_a_day()
    {
        Assert.Equal(2, FriendRules.DailyMax(2, Now.AddHours(-1), Now));
        Assert.Equal(OutingLimits.NewAccountFriendRequests, FriendRules.DailyMax(10, Now.AddHours(-23), Now));
        Assert.Equal(10, FriendRules.DailyMax(10, Now.AddHours(-25), Now));
    }
}
