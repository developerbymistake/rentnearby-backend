using System.Reflection;
using System.Text.RegularExpressions;
using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Tests.FaceAdmin;

// Source-order and shape pins of the admin review (no database). The claim-loop style checks (a real UPDATE, EXPLAIN) are UNRUN-LOCAL.
public class FaceAdminSourceTests
{
    public static string Root() => RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    private static string Service() => Source("RentNearBy.Infrastructure", "Services", "FaceAdmin", "FaceReviewService.cs");

    private static string Body(string text, string method)
    {
        var start = text.IndexOf(method.Contains(" ") ? $"{method}(" : $" {method}(", StringComparison.Ordinal);
        Assert.True(start > 0, method);
        var next = text.IndexOf("\n    public ", start + 10, StringComparison.Ordinal);
        return next < 0 ? text[start..] : text[start..next];
    }

    [Fact]
    public void The_selfie_audit_row_is_written_before_the_url_is_made()
    {
        var body = Body(Service(), "SelfieUrlAsync");
        var audit = body.IndexOf("audit.WriteAsync(AdminAuditActions.FaceSelfieView", StringComparison.Ordinal);
        var url = body.IndexOf("SignedUrl(", StringComparison.Ordinal);
        Assert.True(audit > 0 && url > audit, "audit first, URL after");
        Assert.DoesNotContain("BeginTransaction", body);
    }

    [Fact]
    public void The_frames_audit_row_is_written_before_any_frame_url_is_made()
    {
        var body = Body(Service(), "DetailAsync");
        var audit = body.IndexOf("audit.WriteAsync(AdminAuditActions.FaceCheckView", StringComparison.Ordinal);
        var url = body.IndexOf("SignedUrl(", StringComparison.Ordinal);
        Assert.True(audit > 0 && url > audit, "audit first, URL after");
    }

    [Fact]
    public void No_face_sql_constant_has_a_brace_pair_literal_because_raw_sql_goes_through_string_format()
    {
        var types = new[] { typeof(RentNearBy.Infrastructure.Services.FaceAdmin.FaceAdminSql), typeof(RentNearBy.Infrastructure.Services.Photos.UserPhotosService),
            typeof(RentNearBy.Infrastructure.Services.FacePhotos.FaceCheckSql) };
        var fields = types.SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy))
            .Where(f => f.FieldType == typeof(string) && f.Name.EndsWith("Sql", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(fields);
        foreach (var f in fields)
        {
            var sql = (string)f.GetValue(null)!;
            Assert.DoesNotContain("'{}'", sql);
            Assert.Null(Record.Exception(() => string.Format(sql, 1, 2)));
        }
    }

    [Fact]
    public void The_selfie_route_and_the_detail_route_are_never_cached()
    {
        var handlers = Source("RentNearBy.Api", "Handlers", "AdminFaceReviewHandlers.cs");
        Assert.Equal(2, Regex.Matches(handlers, "Headers.CacheControl = NoStore").Count);
        Assert.Contains("private const string NoStore = \"no-store\"", handlers);
    }

    [Fact]
    public void Approve_copies_the_selfie_first_then_one_transaction_with_audit_and_notice_and_cleans_up_on_a_lost_race()
    {
        var body = Body(Service(), "ApproveAsync");
        var copy = body.IndexOf("CopyToApprovedAsync", StringComparison.Ordinal);
        var tx = body.IndexOf("BeginTransactionAsync", StringComparison.Ordinal);
        var sql = body.IndexOf("FaceAdminSql.ApproveSql", StringComparison.Ordinal);
        var audit = body.IndexOf("AdminAuditActions.FaceApprove", StringComparison.Ordinal);
        var notice = body.IndexOf("FaceNoticeCopy.Verified", StringComparison.Ordinal);
        var commit = body.IndexOf("tx.CommitAsync", StringComparison.Ordinal);
        Assert.True(copy > 0 && copy < tx && tx < sql && sql < audit && audit < notice && notice < commit);
        Assert.Equal(2, Regex.Matches(body, "deletions.DiscardAsync\\(\\[selfie\\]").Count);
        Assert.Contains("ErrorModelChanged", body);
        Assert.Contains("ErrorModelsUnavailable", body);
        Assert.Contains("settler.SettleAsync", body);
    }

    [Fact]
    public void Reject_and_retake_audit_and_notify_inside_the_transaction_with_the_generic_notice()
    {
        var body = Body(Service(), "Task<FaceAdminResult<bool>> DecideAsync");
        Assert.True(body.IndexOf("BeginTransactionAsync", StringComparison.Ordinal) < body.IndexOf("audit.WriteAsync", StringComparison.Ordinal));
        Assert.True(body.IndexOf("audit.WriteAsync", StringComparison.Ordinal) < body.IndexOf("InboxPush.WriteOnceAsync", StringComparison.Ordinal));
        Assert.True(body.IndexOf("InboxPush.WriteOnceAsync", StringComparison.Ordinal) < body.IndexOf("tx.CommitAsync", StringComparison.Ordinal));
        var service = Service();
        Assert.Contains("FaceNoticeCopy.Rejected", service);
        Assert.Contains("FaceNoticeCopy.Retake", service);
    }

    [Fact]
    public void Every_admin_face_route_is_AdminOnly_and_nothing_else_is_mapped()
    {
        var endpoints = Source("RentNearBy.Api", "Endpoints", "AdminFaceReviewEndpoints.cs");
        var maps = Regex.Matches(endpoints, "group\\.Map(Get|Put|Post|Delete)\\(").Count;
        Assert.Equal(9, maps);
        Assert.Equal(maps, Regex.Matches(endpoints, "\\.RequireAuthorization\\(\"AdminOnly\"\\)").Count);
        Assert.Contains("MapAdminFaceReviewEndpoints();", Source("RentNearBy.Api", "Endpoints", "AdminEndpoints.cs"));
    }

    [Fact]
    public void The_reject_chip_and_the_retake_note_never_reach_a_user_notice_or_dto()
    {
        var copy = Source("RentNearBy.Core", "Models", "Face", "FaceNoticeCopy.cs");
        Assert.Contains("Rejected(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceRejected, NotPassedBody)", copy);
        Assert.Contains("Retake(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceRetake, NotPassedBody)", copy);
        var service = Service();
        Assert.DoesNotContain("FaceNoticeCopy.Rejected(moved[0].UserId, checkId, reason", service);
    }

    [Fact]
    public void No_dto_of_the_review_carries_a_selfie_path_an_embedding_a_device_hash_or_frame_paths()
    {
        var banned = new[] { "Embedding", "SelfiePath", "DeviceHash", "FramePaths" };
        var types = typeof(FaceReviewRowDto).Assembly.GetTypes().Where(t => t.Namespace == typeof(FaceReviewRowDto).Namespace && t.Name.StartsWith("Face") && (t.Name.EndsWith("Dto") || t.Name.StartsWith("FaceReview"))).ToList();
        Assert.Contains(typeof(FaceReviewDetailDto), types);
        foreach (var type in types.Where(t => t.Name.StartsWith("FaceReview") || t.Name is "FaceUserSummaryDto" or "FaceLocationDto" or "FaceDuplicateDto"))
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                Assert.DoesNotContain(banned, b => p.Name.Contains(b, StringComparison.OrdinalIgnoreCase));
        foreach (var p in typeof(AdminUserDto).GetProperties())
            Assert.DoesNotContain("Selfie", p.Name, StringComparison.OrdinalIgnoreCase);
        // The list row has no URL of any kind.
        Assert.DoesNotContain(typeof(FaceReviewRowDto).GetProperties(), p => p.Name.Contains("Url", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Account_deletion_still_removes_all_face_data_through_the_face_participant()
    {
        var participant = Source("RentNearBy.Infrastructure", "Services", "FacePhotos", "FaceDeletionParticipant.cs");
        Assert.Contains("EnqueueUserAssetsAsync", participant);
        Assert.Contains("DeleteAllForUserAsync", participant);
        Assert.Contains("FaceChecks", RentNearBy.Infrastructure.Services.FacePhotos.FaceCheckSql.EnqueueUserFaceAssetsSql);
        Assert.Contains("FaceVerifications", RentNearBy.Infrastructure.Services.FacePhotos.FaceCheckSql.EnqueueUserFaceAssetsSql);
    }

    [Fact]
    public void An_upheld_person_report_calls_the_trigger_once_after_the_report_is_resolved()
    {
        var handlers = Source("RentNearBy.Api", "Handlers", "AdminHandlers.cs");
        var resolve = handlers.IndexOf("ListingReports.ResolveAsync(id, adminId, request.ResolutionAction)", StringComparison.Ordinal);
        var hook = handlers.IndexOf("await ReverifyOnUpheldPersonReportAsync(report, faceReverify, http);", resolve, StringComparison.Ordinal);
        Assert.True(resolve > 0 && hook > resolve);
        Assert.Equal(1, Regex.Matches(handlers, "ReverifyOnUpheldPersonReportAsync\\(report").Count);
        var service = Source("RentNearBy.Infrastructure", "Services", "FaceAdmin", "FaceReverifyService.cs");
        Assert.Contains("FaceStatuses.Verified", service);
        Assert.Contains("AdminAuditActions.FaceReverify", service);
    }

    [Fact]
    public void The_re_embed_job_is_hosted_only_in_a_worker_role_and_the_worker_host_registers_it()
    {
        var ext = Source("RentNearBy.Infrastructure", "Services", "FaceAdmin", "FaceAdminExtensions.cs");
        Assert.Contains("FaceRoles.RunsWorker(configuration[\"Face:Role\"] ?? FaceRoles.Api)", ext);
        Assert.Contains("AddHostedService<FaceReembedService>", ext);
        Assert.Contains("services.AddFaceReembed(configuration);", Source("RentNearBy.Api", "Extensions", "FaceWorkerHost.cs"));
        Assert.Contains("services.AddFaceAdmin(configuration);", Source("RentNearBy.Api", "Extensions", "ServiceCollectionExtensions.cs"));
    }

    [Fact]
    public void The_re_embed_job_skips_a_missing_selfie_and_never_changes_the_status()
    {
        var job = Source("RentNearBy.Infrastructure", "Services", "FaceAdmin", "FaceReembedService.cs");
        Assert.Contains("if (bytes is null) return false;", job);
        Assert.DoesNotContain("FaceStatus", job);
        Assert.Contains("FaceAdminSql.ReembedUpdateSql", job);
    }
}
