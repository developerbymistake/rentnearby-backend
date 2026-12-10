using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Tests.Photos;

// BE-02, BE-04, BE-11: the batch plan (parse, resolve) and the verification reset rule are pure logic.
public class UserPhotoPlanTests
{
    private static readonly Guid A = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly Guid C = Guid.Parse("c0000000-0000-4000-8000-000000000003");

    private static string Id(Guid g) => $"{{\"id\":\"{g}\"}}";
    private static string New(string k) => $"{{\"new\":\"{k}\"}}";
    private static string Plan(params string[] items) => "[" + string.Join(",", items) + "]";

    [Fact]
    public void A_good_plan_keeps_its_order()
    {
        var parsed = UserPhotoPlan.Parse(Plan(New("new1"), Id(A), Id(B)), ["new1"]);
        Assert.Null(parsed.ErrorType);
        Assert.Equal([new PhotoPlanItem(null, "new1"), new PhotoPlanItem(A, null), new PhotoPlanItem(B, null)], parsed.Items);
    }

    [Fact]
    public void Two_photos_with_no_file_at_all_is_fine()
        => Assert.Null(UserPhotoPlan.Parse(Plan(Id(A), Id(B)), []).ErrorType);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("\"x\"")]
    [InlineData("[1,2]")]
    [InlineData("[{}, {}]")]
    [InlineData("[{\"id\":\"nope\"},{\"id\":\"nope2\"}]")]
    [InlineData("[{\"id\":\"00000000-0000-0000-0000-000000000000\"},{\"id\":\"b0000000-0000-4000-8000-000000000002\"}]")]
    [InlineData("[{\"id\":5},{\"id\":\"b0000000-0000-4000-8000-000000000002\"}]")]
    [InlineData("[{\"id\":\"a0000000-0000-4000-8000-000000000001\",\"new\":\"new1\"},{\"id\":\"b0000000-0000-4000-8000-000000000002\"}]")]
    [InlineData("[{\"photo\":\"a0000000-0000-4000-8000-000000000001\"},{\"id\":\"b0000000-0000-4000-8000-000000000002\"}]")]
    public void A_malformed_plan_is_PhotoPlanInvalid(string? json)
        => Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(json, ["new1"]).ErrorType);

    [Fact]
    public void An_oversized_plan_is_PhotoPlanInvalid()
        => Assert.Equal(SocialErrorTypes.PhotoPlanInvalid,
            UserPhotoPlan.Parse("[" + string.Join(",", Enumerable.Repeat(Id(A), 40)) + "]", []).ErrorType);

    [Fact]
    public void A_duplicate_id_is_PhotoPlanInvalid()
        => Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(Id(A), Id(A)), []).ErrorType);

    [Fact]
    public void A_duplicate_or_unknown_new_key_is_PhotoPlanInvalid()
    {
        Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(New("new1"), New("new1")), ["new1"]).ErrorType);
        Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(New("new9"), Id(A)), ["new9"]).ErrorType);
    }

    [Fact]
    public void A_new_key_without_a_file_is_PhotoPlanInvalid()
        => Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(New("new1"), Id(A)), []).ErrorType);

    [Fact]
    public void A_file_the_plan_does_not_use_is_PhotoPlanInvalid()
    {
        Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(Id(A), Id(B)), ["new2"]).ErrorType);
        Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(New("new1"), Id(A)), ["new1", "new1"]).ErrorType);
    }

    [Fact]
    public void The_count_is_checked_after_the_shape()
    {
        Assert.Equal(SocialErrorTypes.PhotosMinimum, UserPhotoPlan.Parse(Plan(Id(A)), []).ErrorType);
        Assert.Equal(SocialErrorTypes.PhotosMinimum, UserPhotoPlan.Parse("[]", []).ErrorType);
        Assert.Equal(SocialErrorTypes.PhotosMax, UserPhotoPlan.Parse(Plan(Id(A), Id(B), Id(C), New("new1")), ["new1"]).ErrorType);
        Assert.Equal(SocialErrorTypes.PhotoPlanInvalid, UserPhotoPlan.Parse(Plan(Id(A)), ["new1"]).ErrorType);
    }

    private static UserPhotoRow Row(Guid id, short pos) => new()
    {
        Id = id, Position = pos, PhotoUrl = $"https://x/{id}", FilePath = $"bakhli/user_u/profile/{id}", CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static readonly UserPhotoRow[] Stored = [Row(A, 1), Row(B, 2)];

    [Fact]
    public void Resolve_keeps_stored_photos_and_adds_the_new_ones_in_plan_order()
    {
        var uploaded = new Dictionary<string, NewPhoto> { ["new1"] = new("https://x/n", "bakhli/user_u/profile/n") };
        var final = UserPhotoPlan.Resolve(Stored, [new PhotoPlanItem(null, "new1"), new PhotoPlanItem(B, null)], uploaded)!;
        Assert.Equal(2, final.Count);
        Assert.NotEqual(A, final[0].Id);
        Assert.Equal("bakhli/user_u/profile/n", final[0].Path);
        Assert.Equal(B, final[1].Id);
        Assert.Equal(Stored[1].FilePath, final[1].Path);
    }

    [Fact]
    public void Resolve_refuses_an_id_that_is_not_stored_or_a_missing_upload()
    {
        Assert.Null(UserPhotoPlan.Resolve(Stored, [new PhotoPlanItem(C, null), new PhotoPlanItem(A, null)], new Dictionary<string, NewPhoto>()));
        Assert.Null(UserPhotoPlan.Resolve(Stored, [new PhotoPlanItem(null, "new1"), new PhotoPlanItem(A, null)], new Dictionary<string, NewPhoto>()));
    }

    [Fact]
    public void AfterRemove_moves_the_next_photo_up_and_refuses_a_foreign_id()
    {
        var left = UserPhotoPlan.AfterRemove([Row(A, 1), Row(B, 2), Row(C, 3)], A)!;
        Assert.Equal([B, C], left.Select(p => p.Id));
        Assert.Null(UserPhotoPlan.AfterRemove(Stored, C));
        Assert.Empty(UserPhotoPlan.AfterRemove([Row(A, 1)], A)!);
    }

    private static FinalPhoto Kept(Guid id) => new(id, "u", $"bakhli/user_u/profile/{id}", DateTime.UtcNow);
    private static FinalPhoto Fresh() => new(Guid.NewGuid(), "u", "pn", DateTime.UtcNow);

    // A check still waiting restarts when Main changes or a photo goes. Adding a third, or swapping 2 and 3, does not.
    [Fact]
    public void Reset_rule_truth_table()
    {
        UserPhotoRow[] three = [Row(A, 1), Row(B, 2), Row(C, 3)];
        Assert.False(UserPhotoPlan.ResetNeeded(Stored, [Kept(A), Kept(B)], FaceStatuses.Review));
        Assert.False(UserPhotoPlan.ResetNeeded(Stored, [Kept(A), Kept(B), Fresh()], FaceStatuses.Review));
        Assert.False(UserPhotoPlan.ResetNeeded(three, [Kept(A), Kept(C), Kept(B)], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(Stored, [Kept(B), Kept(A)], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(Stored, [Fresh(), Kept(B)], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(Stored, [Kept(A), Fresh()], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(three, [Kept(A), Kept(B)], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(three, [Kept(B), Kept(C)], FaceStatuses.Review));
        Assert.True(UserPhotoPlan.ResetNeeded(Stored, [], FaceStatuses.Review));
        Assert.False(UserPhotoPlan.ResetNeeded([], [Fresh(), Fresh()], FaceStatuses.Review));
    }

    [Fact]
    public void A_verified_user_keeps_the_tick_on_any_change_and_only_unchecked_photos_are_marked()
    {
        Assert.False(UserPhotoPlan.ResetNeeded(Stored, [Fresh(), Kept(B)], FaceStatuses.Verified));
        Assert.False(UserPhotoPlan.ResetNeeded(Stored, [Kept(B)], FaceStatuses.Verified));
        Assert.True(UserPhotoPlan.ResetNeeded(Stored, [], FaceStatuses.Verified));
        Assert.True(UserPhotoPlan.RecheckDue(Fresh() with { IsNew = true }, FaceStatuses.Verified));
        Assert.True(UserPhotoPlan.RecheckDue(Kept(A) with { RecheckDue = true }, FaceStatuses.Verified));
        Assert.False(UserPhotoPlan.RecheckDue(Kept(A), FaceStatuses.Verified));
        foreach (var other in new[] { FaceStatuses.None, FaceStatuses.Checking, FaceStatuses.Review, FaceStatuses.Rejected })
            Assert.False(UserPhotoPlan.RecheckDue(Fresh() with { IsNew = true }, other));
    }

    [Fact]
    public void Removed_paths_are_the_dropped_files_and_a_legacy_mirror_file()
    {
        var removed = UserPhotoPlan.RemovedPaths(Stored, Stored[0].FilePath, [Kept(A), Fresh()]);
        Assert.Equal([Stored[1].FilePath], removed);

        Assert.Equal(["bakhli/user_u/profile/old"], UserPhotoPlan.RemovedPaths([], "bakhli/user_u/profile/old", [Fresh(), Fresh()]));
        Assert.Empty(UserPhotoPlan.RemovedPaths([], null, [Fresh(), Fresh()]));
        Assert.Empty(UserPhotoPlan.RemovedPaths(Stored, Stored[0].FilePath, [Kept(A), Kept(B)]));
        Assert.Equal([Stored[0].FilePath], UserPhotoPlan.RemovedPaths(Stored, Stored[0].FilePath, [Kept(B), Fresh()]));
    }
}
