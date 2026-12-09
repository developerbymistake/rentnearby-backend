using RentNearBy.Infrastructure.Services.FaceAdmin;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Tests.FaceAdmin;

public class FaceAdminSqlTests
{
    private static readonly string[] Lists = [FaceAdminSql.PendingFirstSql, FaceAdminSql.PendingAfterSql, FaceAdminSql.DoneFirstSql, FaceAdminSql.DoneAfterSql];
    private static readonly string[] Decisions = [FaceAdminSql.ApproveSql, FaceAdminSql.RejectSql, FaceAdminSql.RetakeSql];

    [Fact]
    public void The_pending_list_uses_the_literal_partial_index_predicate_and_a_row_value_keyset_oldest_first()
    {
        foreach (var sql in new[] { FaceAdminSql.PendingFirstSql, FaceAdminSql.PendingAfterSql })
        {
            Assert.Contains("c.\"State\" = 'AwaitingAdmin'", sql);
            Assert.Contains("ORDER BY c.\"CreatedAt\", c.\"Id\" LIMIT @take", sql);
        }
        Assert.Contains("(c.\"CreatedAt\", c.\"Id\") > (@at, @id)", FaceAdminSql.PendingAfterSql);
        Assert.DoesNotContain("OFFSET", FaceAdminSql.PendingFirstSql + FaceAdminSql.PendingAfterSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_done_list_is_newest_first_and_bounded_by_a_window()
    {
        foreach (var sql in new[] { FaceAdminSql.DoneFirstSql, FaceAdminSql.DoneAfterSql })
        {
            Assert.Contains("c.\"DecidedAt\" > now() - (@days * interval '1 day')", sql);
            Assert.Contains("ORDER BY c.\"DecidedAt\" DESC, c.\"Id\" DESC LIMIT @take", sql);
        }
        Assert.Contains("(c.\"DecidedAt\", c.\"Id\") < (@at, @id)", FaceAdminSql.DoneAfterSql);
    }

    [Fact]
    public void A_list_row_never_selects_a_picture_an_embedding_or_a_device()
    {
        foreach (var sql in Lists)
        {
            foreach (var column in new[] { "FramePaths", "Embedding", "DeviceHash", "SelfiePath", "Latitude", "Longitude", "IpCity" })
                Assert.DoesNotContain(column, sql);
        }
    }

    [Fact]
    public void Every_decision_is_one_guarded_statement_on_AwaitingAdmin_and_a_user_in_Review()
    {
        foreach (var sql in Decisions)
        {
            Assert.Contains("c.\"State\" = 'AwaitingAdmin'", sql);
            Assert.Contains("u.\"FaceStatus\" = 'Review'", sql);
            Assert.Contains("FOR UPDATE OF c, u", sql);
            Assert.Contains("f.\"State\" = 'AwaitingAdmin'", sql);
            Assert.Contains("EXISTS (SELECT 1 FROM moved)", sql);
            Assert.Contains("\"DecidedByAdminId\" = @admin", sql);
            Assert.DoesNotContain("'{}'", sql);
        }
    }

    [Fact]
    public void Reject_and_retake_clear_everything_sensitive_queue_the_frames_and_move_the_user_in_the_same_statement()
    {
        foreach (var sql in new[] { FaceAdminSql.RejectSql, FaceAdminSql.RetakeSql })
        {
            Assert.Contains(FaceCheckSql.ClearSensitiveSet, sql);
            Assert.Contains("INSERT INTO \"CloudinaryDeletions\"", sql);
            Assert.Contains("unnest(cur.\"FramePaths\")", sql);
        }
        Assert.Contains("\"State\" = 'AdminRejected', \"Decision\" = 'Rejected'", FaceAdminSql.RejectSql);
        Assert.Contains("SET \"FaceStatus\" = 'Rejected'", FaceAdminSql.RejectSql);
        Assert.Contains("\"State\" = 'Retake', \"Decision\" = 'Retake'", FaceAdminSql.RetakeSql);
        Assert.Contains("SET \"FaceStatus\" = 'None'", FaceAdminSql.RetakeSql);
    }

    [Fact]
    public void Approve_upserts_the_permanent_record_verifies_the_user_and_queues_every_frame_and_the_replaced_selfie()
    {
        var sql = FaceAdminSql.ApproveSql;
        Assert.Contains("c.\"Embedding\" IS NOT NULL", sql);
        Assert.Contains("\"State\" = 'Approved', \"Decision\" = 'Approved'", sql);
        Assert.Contains("\"FramePaths\" = ARRAY[]::text[]", sql);
        Assert.Contains("\"Embedding\" = NULL", sql);
        Assert.Contains("ON CONFLICT (\"UserId\") DO UPDATE", sql);
        Assert.Contains("old.\"SelfiePath\" IS DISTINCT FROM @selfie", sql);
        Assert.Contains("round(cur.\"Latitude\"::numeric, 2)", sql);
        Assert.Contains("SET \"FaceStatus\" = 'Verified', \"FaceVerifiedAt\" = now()", sql);
        Assert.Contains("@embeddingModel", sql);
    }

    [Fact]
    public void Dismiss_only_clears_the_duplicate_flag_of_a_waiting_check()
    {
        Assert.Contains("SET \"DuplicateFlag\" = false", FaceAdminSql.DismissSql);
        Assert.Contains("\"State\" = 'AwaitingAdmin'", FaceAdminSql.DismissSql);
        Assert.DoesNotContain("FaceStatus", FaceAdminSql.DismissSql);
    }

    [Fact]
    public void The_re_embed_update_is_guarded_on_the_old_model_and_never_touches_the_status()
    {
        Assert.Contains("\"EmbeddingModel\" = @old", FaceAdminSql.ReembedUpdateSql);
        Assert.DoesNotContain("FaceStatus", FaceAdminSql.ReembedUpdateSql + FaceAdminSql.ReembedCandidatesSql);
        Assert.Contains("\"SelfiePath\" IS NOT NULL", FaceAdminSql.ReembedCandidatesSql);
        Assert.Contains("\"EmbeddingModel\" <> @current", FaceAdminSql.ReembedCandidatesSql);
        Assert.Contains("ORDER BY \"UserId\" LIMIT @batch", FaceAdminSql.ReembedCandidatesSql);
    }

    [Fact]
    public void The_device_count_is_a_detail_read_only()
    {
        Assert.Contains("\"DeviceHash\" = @device", FaceAdminSql.DeviceAccountsSql);
        Assert.DoesNotContain("DeviceAccountsSql", File.ReadAllText(Path.Combine(FaceAdminSourceTests.Root(), "RentNearBy.Infrastructure", "Services", "FaceAdmin", "FaceReviewService.cs")).Split("ListAsync")[1].Split("DetailAsync")[0]);
    }
}
