using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Tests.Face;

// BE-31: account deletion removes ALL face data and queues every photo path before the cascade.
public class FaceAccountDeletionTests
{
    private static string Root() => RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    [Fact]
    public void The_main_photo_paths_are_queued_before_the_cascade_and_the_face_paths_inside_the_same_transaction()
    {
        var sql = CloudinaryDeletionQueue.EnqueueUserAssetsSql;
        Assert.Contains("\"FilePath\" AS p FROM \"UserPhotos\" WHERE \"UserId\" = @user", sql);
        Assert.Contains("\"ProfilePhotoPath\" FROM \"Users\"", sql);
        var service = Source("RentNearBy.Infrastructure", "Services", "AccountDeletionService.cs");
        var enqueue = service.IndexOf("CloudinaryDeletionQueue.EnqueueUserAssetsAsync", StringComparison.Ordinal);
        var participants = service.IndexOf("participant.OnDeletingAsync", StringComparison.Ordinal);
        var userDelete = service.IndexOf("context.Users", enqueue, StringComparison.Ordinal);
        Assert.True(participants > 0 && participants < userDelete, "participants (face included) run before the Users row goes");
        Assert.True(enqueue > 0 && enqueue < userDelete);
        Assert.True(service.IndexOf("tx.CommitAsync", userDelete, StringComparison.Ordinal) > userDelete);
    }

    [Fact]
    public void The_face_participant_is_registered_with_the_other_deletion_participants_and_orders_uniquely()
    {
        var registration = Source("RentNearBy.Api", "Extensions", "FaceStoreExtensions.cs");
        Assert.Contains("IAccountDeletionParticipant, FaceDeletionParticipant", registration);
        Assert.Contains("AddHostedService<FaceCleanupService>", registration);
        Assert.Contains("AddHostedService<FaceCheckPurgeService>", registration);
        Assert.Contains("AddHostedService<FaceStoreStartupCheck>", registration);
        Assert.Contains("services.AddFaceStore();", Source("RentNearBy.Api", "Extensions", "ServiceCollectionExtensions.cs"));
        var orders = Directory.EnumerateFiles(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services"), "*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText).SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s, "public int Order => (\\d+);").Select(m => m.Groups[1].Value)).ToList();
        Assert.Equal(1, orders.Count(o => o == "30"));
    }

    [Fact]
    public void The_coverage_table_no_longer_says_face_data_survives_the_deletion()
    {
        var coverage = AccountDeletionCoverage.Tables.Where(t => t.Table is "FaceChecks" or "FaceVerifications").ToList();
        Assert.Equal(2, coverage.Count);
        foreach (var row in coverage)
        {
            Assert.DoesNotContain("not deleted", row.Reason);
            Assert.Contains("FaceDeletionParticipant", row.Reason);
        }
    }

    [Fact]
    public void The_face_pictures_go_after_the_commit_by_row_then_by_prefix_and_without_keys_nothing_is_called()
    {
        var src = Source("RentNearBy.Infrastructure", "Services", "FacePhotos", "FaceDeletionParticipant.cs");
        Assert.Contains("EnqueueUserAssetsAsync(db, userId, ct)", src);
        var after = src[src.IndexOf("AfterCommitAsync", StringComparison.Ordinal)..];
        Assert.True(after.IndexOf("RunNowAsync", StringComparison.Ordinal) < after.IndexOf("DeleteAllForUserAsync", StringComparison.Ordinal));
        Assert.Contains("IsConfigured(configuration)", after);
        Assert.Contains("catch (Exception ex)", after);
    }

    [Fact]
    public async Task The_store_prefix_pass_removes_frames_and_the_approved_selfie_of_that_user_only()
    {
        var store = new RecordingFacePhotoStore();
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var mine = await store.SaveFrameAsync(user, Guid.NewGuid(), new MemoryStream([1]));
        var approved = await store.CopyToApprovedAsync(user, mine);
        var theirs = await store.SaveFrameAsync(other, Guid.NewGuid(), new MemoryStream([2]));
        await store.DeleteAllForUserAsync(user);
        Assert.DoesNotContain(mine, store.Files.Keys);
        Assert.DoesNotContain(approved, store.Files.Keys);
        Assert.Contains(theirs, store.Files.Keys);
    }
}
