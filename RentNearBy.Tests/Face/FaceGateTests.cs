using System.Reflection;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Face;

// BE-23..25 (spec 4.3): the photo check gate on join send, link redeem and create. Pure checks: no database.
public class FaceGateTests
{
    private static string Root() => RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    private static string Method(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, startMarker);
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        return text[start..(end < 0 ? text.Length : end)];
    }

    [Theory]
    [InlineData(FaceStatuses.None, 0, FaceGateRules.NeedsPhotos)]
    [InlineData(FaceStatuses.None, 1, FaceGateRules.NeedsPhotos)]
    [InlineData(FaceStatuses.None, 2, FaceGateRules.NotVerified)]
    [InlineData(FaceStatuses.None, 3, FaceGateRules.NotVerified)]
    [InlineData(FaceStatuses.Rejected, 2, FaceGateRules.Rejected)]
    [InlineData(FaceStatuses.Rejected, 1, FaceGateRules.NeedsPhotos)]
    [InlineData(FaceStatuses.Checking, 3, FaceGateRules.UnderReview)]
    [InlineData(FaceStatuses.Review, 3, FaceGateRules.UnderReview)]
    public void State_tells_the_app_which_sheet_to_open(string status, int photos, string expected)
        => Assert.Equal(expected, FaceGateRules.State(status, photos));

    [Fact]
    public void Only_Verified_opens_the_gate()
    {
        foreach (var status in FaceStatuses.All) Assert.Equal(status == FaceStatuses.Verified, FaceGateRules.Open(status));
        Assert.False(FaceGateRules.Open(null));
        Assert.False(FaceGateRules.Open("anything else"));
    }

    [Fact]
    public void The_photo_count_is_read_only_for_a_user_who_is_not_waiting_on_a_check()
    {
        Assert.True(FaceGateRules.NeedsPhotoCount(FaceStatuses.None));
        Assert.True(FaceGateRules.NeedsPhotoCount(FaceStatuses.Rejected));
        Assert.False(FaceGateRules.NeedsPhotoCount(FaceStatuses.Checking));
        Assert.False(FaceGateRules.NeedsPhotoCount(FaceStatuses.Review));
        Assert.False(FaceGateRules.NeedsPhotoCount(FaceStatuses.Verified));
    }

    [Fact]
    public void The_state_words_are_the_four_of_the_spec_and_never_a_reason()
    {
        Assert.Equal(["NeedsPhotos", "NotVerified", "UnderReview", "Rejected"], FaceGateRules.States);
    }

    [Fact]
    public async Task A_verified_user_is_never_refused_and_costs_no_statement()
    {
        // A null context would throw if any SQL ran.
        Assert.Null(await FaceGate.RefusalAsync(null!, Guid.NewGuid(), FaceStatuses.Verified, CancellationToken.None));
    }

    [Fact]
    public async Task A_user_who_waits_on_a_check_is_refused_without_a_photo_count_statement()
    {
        var refusal = await FaceGate.RefusalAsync(null!, Guid.NewGuid(), FaceStatuses.Review, CancellationToken.None);
        Assert.NotNull(refusal);
        Assert.Equal(SocialErrorTypes.FaceVerifyRequired, refusal!.Type);
        Assert.Equal(FaceGateRules.UnderReview, State(refusal.Data));
    }

    private static string? State(object? data) => (string?)data!.GetType().GetProperty("state")!.GetValue(data);

    [Fact]
    public void The_refusal_is_a_403_with_a_short_friendly_text_that_says_nothing_about_the_check()
    {
        Assert.Equal(403, SocialErrorTypes.StatusOf(SocialErrorTypes.FaceVerifyRequired));
        Assert.Equal("Verify your photo first.", SocialErrorTypes.MessageOf(SocialErrorTypes.FaceVerifyRequired));
        Assert.Equal("FaceVerifyRequired", SocialErrorTypes.FaceVerifyRequired);
        Assert.Contains(SocialErrorTypes.FaceVerifyRequired, SocialErrorTypes.All);
    }

    [Fact]
    public void A_403_does_not_give_the_permit_back_so_the_gate_runs_before_the_create_quota()
    {
        var create = Method(Source("RentNearBy.Api", "Handlers", "Trips", "TripItemHandlers.cs"), "public static async Task<IResult> Create(", "public static async Task<IResult> GetById(");
        var gate = create.IndexOf("FaceRefusalAsync(", StringComparison.Ordinal);
        Assert.True(gate > 0);
        Assert.True(create.IndexOf("HeadAsync(", StringComparison.Ordinal) < gate);
        Assert.True(gate < create.IndexOf("WriteWithIpAsync(", StringComparison.Ordinal));
        Assert.Contains("GateEnabledAsync()", create[..gate]);
        Assert.Contains("head.HasProfile", create[..gate]);
    }

    [Fact]
    public void Create_head_reads_the_face_status_in_its_one_statement()
    {
        Assert.Contains("u.\"FaceStatus\"", OutingService.HeadSql);
        Assert.Equal(FaceStatuses.None, new OutingCreatorHead().FaceStatus);
    }

    [Theory]
    [InlineData("TripJoinHandlers.cs", "public static async Task<IResult> Send(", "public static Task<IResult> CancelMine(")]
    [InlineData("TripInviteLinkHandlers.cs", "public static async Task<IResult> Redeem(", "private static Guid Caller(")]
    public void Join_send_and_link_redeem_pass_the_gate_switch_to_the_shared_guard(string file, string start, string end)
    {
        var body = Method(Source("RentNearBy.Api", "Handlers", "Trips", file), start, end);
        Assert.Contains("SocialSql.GuardAsync(db, me, touchesOther: true, ct, requireFace: await faceFlags.GateEnabledAsync())", body);
        Assert.True(body.IndexOf("AttemptAsync(", StringComparison.Ordinal) < body.IndexOf("GuardAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void Me_tells_the_app_that_the_gate_is_on()
    {
        var src = Source("RentNearBy.Api", "Handlers", "Social", "ProfileHandlers.cs");
        Assert.Contains("dto.FaceGate = await faceFlags.GateEnabledAsync();", src);
        Assert.NotNull(typeof(RentNearBy.Core.DTOs.Social.SocialMeDto).GetProperty("FaceGate"));
    }

    [Fact]
    public void Accepting_an_invite_is_gated_like_a_join()
    {
        var src = Source("RentNearBy.Api", "Handlers", "Buddy", "Be2", "TripSharingHandlers.cs");
        var body = Method(src, "public static Task<IResult> AcceptInvite(", "public static Task<IResult> DeclineInvite(");
        var gate = body.IndexOf("requireFace: true", StringComparison.Ordinal);
        Assert.Contains("faceFlags.GateEnabledAsync()", body[..gate]);
        Assert.True(gate < body.IndexOf("service.AcceptAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void Chat_friend_request_and_the_other_social_writes_stay_open_without_a_photo_check()
    {
        foreach (var file in new[]
        {
            new[] { "RentNearBy.Api", "Handlers", "Social", "SocialChatHandlers.cs" },
            new[] { "RentNearBy.Api", "Handlers", "Social", "SocialHttp.cs" },
            new[] { "RentNearBy.Api", "Handlers", "Social", "SocialSendGuard.cs" },
            new[] { "RentNearBy.Api", "Handlers", "Social", "FeedbackHandlers.cs" },
            new[] { "RentNearBy.Api", "Handlers", "Friends", "FriendHandlers.cs" },
        })
            Assert.DoesNotContain("requireFace", Source(file));
    }

    [Fact]
    public void The_shared_guard_defaults_to_open_and_checks_the_face_after_the_profile_and_before_the_hold()
    {
        var sql = Source("RentNearBy.Infrastructure", "Services", "Social", "SocialSql.cs");
        var guard = Method(sql, "public static async Task<GuardFail?> GuardAsync(", "private sealed class GuardRow");
        Assert.Contains("bool requireFace = false", guard);
        var profile = guard.IndexOf("ProfileRequired", StringComparison.Ordinal);
        var face = guard.IndexOf("FaceGate.RefusalAsync", StringComparison.Ordinal);
        var hold = guard.IndexOf("SocialOnHold", StringComparison.Ordinal);
        Assert.True(profile < face && face < hold);
        Assert.Contains("requireFace &&", guard);
        var field = typeof(SocialSql).GetField("GuardSql", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Contains("\"FaceStatus\"", (string)field.GetValue(null)!);
    }

    [Fact]
    public void The_photo_count_statement_is_one_indexed_count_by_user()
    {
        Assert.Contains("FROM \"UserPhotos\" WHERE \"UserId\" = @me", (string)typeof(FaceGate).GetField("PhotoCountSql", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!);
    }
}
