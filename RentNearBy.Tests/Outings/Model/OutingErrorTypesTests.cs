using System.Reflection;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Model;

// The frozen error table (LANES 2.2): every wire type has its HTTP status and a safe default message.
public class OutingErrorTypesTests
{
    public static TheoryData<string, int> Contract()
    {
        var data = new TheoryData<string, int>();
        foreach (var (type, status) in SocialErrorTypes.Contract) data.Add(type, status);
        return data;
    }

    [Theory]
    [MemberData(nameof(Contract))]
    public void EveryContractType_HasItsStatus_AndAMessage(string type, int status)
    {
        Assert.Equal(status, SocialErrorTypes.StatusOf(type));
        var message = SocialErrorTypes.MessageOf(type);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.NotEqual("Invalid request.", message);
    }

    [Fact]
    public void ContractTable_HoldsEveryTypeOfTheContract()
    {
        string[] expected =
        [
            "InvalidPlan", "TextNotAllowed", "TextTooLong", "SelfRequest", "TripDatesInvalid", "TripTooLong",
            "PeopleInvalid", "SightseeingDatesInvalid", "EventTaxiShape", "StayDatesOutsideTrip",
            "SeekerOnly", "ProfileRequired", "GenderRuleRefused", "PlusRequired", "SocialOnHold", "FriendRequestsOnHold", "NotTripOwner",
            "IdentityLocked",
            "TripNotFound", "PersonNotFound",
            "PlanLimitReached", "EventLimitReached", "RideLimitReached", "ItemLockedByPlan", "OutingReadOnly", "OutingHidden", "TripNotStarted", "TripCompleted",
            "LocationRequired", "TripVersionConflict", "SeatsBelowJoined", "RemoveMembersFirst", "UseJoinRequest", "TripFull",
            "TripRequestsFull", "AlreadyMember", "AlreadyRequested", "AskAgainLater", "CannotRejoin", "JoinClosed", "JoinRequestGone",
            "TripGenderMismatch", "TripDatesLocked", "PlanLocked", "TripDatesRequired", "DayInPast", "EventTooSoon", "StayNotForEvents",
            "TaxiNotForRides", "TripHasOpenBalances", "AlreadyFriends", "FriendWaitingLimit", "FriendResendCooldown", "FriendLimit", "CannotAddNow",
            "RequestEnded",
            "PlaceOutsideCity",
            "CreateLimit", "JoinRequestLimit", "FriendDailyLimit", "NewChatLimit", "TooManyRequests", "FeedbackTooSoon",
            "CityCatalogUnavailable",
        ];
        Assert.Equal(expected.OrderBy(t => t, StringComparer.Ordinal).ToArray(),
            SocialErrorTypes.Contract.Keys.OrderBy(t => t, StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData("InvalidPlan", 400)]
    [InlineData("GenderRuleRefused", 403)]
    [InlineData("IdentityLocked", 403)]
    [InlineData("TripNotFound", 404)]
    [InlineData("PlanLimitReached", 409)]
    [InlineData("EventLimitReached", 409)]
    [InlineData("OutingReadOnly", 409)]
    [InlineData("TripGenderMismatch", 409)]
    [InlineData("LocationRequired", 409)]
    [InlineData("RequestEnded", 409)]
    [InlineData("TripDatesRequired", 409)]
    [InlineData("PlaceOutsideCity", 422)]
    [InlineData("CreateLimit", 429)]
    [InlineData("JoinRequestLimit", 429)]
    [InlineData("FriendDailyLimit", 429)]
    [InlineData("NewChatLimit", 429)]
    [InlineData("FeedbackTooSoon", 429)]
    [InlineData("CityCatalogUnavailable", 503)]
    public void Statuses_ArePinned(string type, int status) => Assert.Equal(status, SocialErrorTypes.StatusOf(type));

    [Fact]
    public void EveryTable_ResolvesItsOwnTypes_ThroughTheSocialTable()
    {
        foreach (var type in SocialErrorTypes.All.Concat(BuddyErrorTypes.All).Concat(FriendErrorTypes.All))
        {
            Assert.InRange(SocialErrorTypes.StatusOf(type), 400, 503);
            Assert.False(string.IsNullOrWhiteSpace(SocialErrorTypes.MessageOf(type)), type);
        }
        Assert.Equal(404, BuddyErrorTypes.StatusOf(FriendErrorTypes.PersonNotFound));
        Assert.Equal(429, SocialErrorTypes.StatusOf(FriendErrorTypes.FriendDailyLimit));
    }

    [Fact]
    public void NoTypeIsDefinedInTwoTables()
    {
        var all = SocialErrorTypes.All.Concat(BuddyErrorTypes.All).Concat(FriendErrorTypes.All).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
    }

    // Deleted and never-created wire strings: no constant of the three tables may carry them.
    [Fact]
    public void RemovedTypes_AreGone()
    {
        var constants = new[] { typeof(SocialErrorTypes), typeof(BuddyErrorTypes), typeof(FriendErrorTypes) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var removed in SocialErrorTypes.Removed)
            Assert.DoesNotContain(removed, constants);
        Assert.DoesNotContain("AlreadyBuddies", constants);
        Assert.DoesNotContain("BuddyLimit", constants);
        Assert.DoesNotContain("BuddyRequestsOnHold", constants);
        Assert.DoesNotContain("WaitingLimit", constants);
    }

    // A non-owner never reads a word about a subscription.
    [Fact]
    public void ReadOnlyMessage_HasNoBillingWord()
    {
        var message = SocialErrorTypes.MessageOf(SocialErrorTypes.OutingReadOnly).ToLowerInvariant();
        foreach (var word in new[] { "lock", "subscri", "plus", "upgrade", "billing", "pay", "free" })
            Assert.DoesNotContain(word, message);
        var hidden = SocialErrorTypes.MessageOf(SocialErrorTypes.OutingHidden).ToLowerInvariant();
        Assert.DoesNotContain("admin", hidden);
        Assert.DoesNotContain("report", hidden);
    }

    [Fact]
    public void Messages_NeverLeakTechnicalText()
    {
        foreach (var type in SocialErrorTypes.All.Concat(FriendErrorTypes.All))
        {
            var message = SocialErrorTypes.MessageOf(type);
            Assert.DoesNotContain("Exception", message);
            Assert.DoesNotContain("SQL", message);
            Assert.DoesNotContain("{", message);
        }
    }

    [Fact]
    public void WriteGateRefusal_OwnerLearnsTheLock_EveryoneElseOnlyReadOnly()
    {
        var at = Dates.Now;
        Assert.Null(OutingWriteGate.Refusal(OutingStates.Active, null, null, isOwner: false));
        Assert.Equal(SocialErrorTypes.ItemLockedByPlan, OutingWriteGate.Refusal(OutingStates.Active, at, null, isOwner: true));
        Assert.Equal(SocialErrorTypes.OutingReadOnly, OutingWriteGate.Refusal(OutingStates.Active, at, null, isOwner: false));
        Assert.Equal(SocialErrorTypes.OutingHidden, OutingWriteGate.Refusal(OutingStates.Active, at, at, isOwner: true));
        Assert.Equal(SocialErrorTypes.OutingHidden, OutingWriteGate.Refusal(OutingStates.Active, null, at, isOwner: false));
        Assert.Equal(SocialErrorTypes.TripCompleted, OutingWriteGate.Refusal(OutingStates.Completed, null, null, isOwner: true));
        Assert.Equal(SocialErrorTypes.TripNotFound, OutingWriteGate.Refusal(OutingStates.Deleted, null, null, isOwner: true));
    }

    // One sample file per wire type: its status equals the table, and its data carries exactly the contract members.
    [Fact]
    public void ErrorSamples_CoverEveryContractType_WithTheTableStatus()
    {
        var index = OutingModel.Sample("_index.json");
        var files = index["errors"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Equal(SocialErrorTypes.Contract.Count, files.Count);
        foreach (var (type, status) in SocialErrorTypes.Contract)
        {
            var sample = OutingModel.Sample($"error_{type}.json");
            Assert.Equal(type, (string)sample["type"]!);
            Assert.Equal(status, (int)sample["status"]!);
        }
    }

    [Theory]
    [InlineData("InvalidPlan", "field")]
    [InlineData("TextNotAllowed", "field,reason")]
    [InlineData("TextTooLong", "field,max")]
    [InlineData("GenderRuleRefused", "joinGender,reason")]
    [InlineData("PlusRequired", "canUpgrade,feature,planState")]
    [InlineData("SocialOnHold", "retryAfterSeconds,until")]
    [InlineData("FriendRequestsOnHold", "retryAfterSeconds,until")]
    [InlineData("PlanLimitReached", "canUpgrade,freeLimit,kind,limit,locked,paidLimit,planState,used")]
    [InlineData("EventLimitReached", "canUpgrade,freeLimit,kind,limit,locked,paidLimit,planState,used")]
    [InlineData("ItemLockedByPlan", "canUpgrade,kind,lockReason,planState")]
    [InlineData("TripVersionConflict", "version")]
    [InlineData("SeatsBelowJoined", "joined")]
    [InlineData("RemoveMembersFirst", "count")]
    [InlineData("UseJoinRequest", "tripId")]
    [InlineData("AskAgainLater", "availableAt,retryAfterSeconds")]
    [InlineData("TripGenderMismatch", "joinGender")]
    [InlineData("TripDatesRequired", "dateMode,windowMonths")]
    [InlineData("FriendWaitingLimit", "availableAt,max,retryAfterSeconds,serverNow,waiting")]
    [InlineData("FriendResendCooldown", "availableAt,retryAfterSeconds,serverNow")]
    [InlineData("FriendLimit", "max")]
    [InlineData("CreateLimit", "nextAllowedAt,retryAfterSeconds")]
    [InlineData("JoinRequestLimit", "canUpgrade,max,open")]
    [InlineData("FriendDailyLimit", "availableAt,canUpgrade,max,retryAfterSeconds,serverNow,used")]
    [InlineData("NewChatLimit", "availableAt,canUpgrade,limit,retryAfterSeconds,serverNow,used")]
    [InlineData("FeedbackTooSoon", "nextAllowedAt,retryAfterSeconds")]
    public void ErrorSampleData_HasExactlyTheContractMembers(string type, string members)
    {
        var data = OutingModel.Sample($"error_{type}.json")["data"]!.AsObject();
        Assert.Equal(members, string.Join(",", data.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)));
    }

    [Fact]
    public void OutingReadOnlySample_CarriesNoData()
        => Assert.Null(OutingModel.Sample("error_OutingReadOnly.json")["data"]);
}
