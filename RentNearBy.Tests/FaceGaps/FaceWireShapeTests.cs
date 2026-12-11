using System.Reflection;
using System.Text.Json;
using RentNearBy.Core.DTOs.Face;

namespace RentNearBy.Tests.FaceGaps;

public class FaceWireShapeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string[] Keys<T>(T value) where T : notnull
        => JsonDocument.Parse(JsonSerializer.Serialize(value, Web)).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static string[] Sorted(params string[] keys) => keys.OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void The_status_answer_has_the_six_keys_the_app_reads()
        => Assert.Equal(Sorted("status", "verifiedAt", "triesLeft", "nextTryAt", "photoCount", "lastResult"), Keys(new FaceStatusDto()));

    [Fact]
    public void The_last_result_holds_only_the_state_and_the_hint()
        => Assert.Equal(Sorted("state", "hint"), Keys(new FaceLastResultDto()));

    [Fact]
    public void The_session_answer_has_the_six_keys_the_app_reads()
        => Assert.Equal(Sorted("sessionId", "nonce", "steps", "expiresAt", "triesLeft", "integrityNonce"), Keys(new FaceSessionDto()));

    [Fact]
    public void The_accepted_answer_is_only_the_check_id()
        => Assert.Equal(Sorted("checkId"), Keys(new FaceAcceptedDto()));

    [Fact]
    public void The_check_answer_has_the_four_keys_the_app_reads()
        => Assert.Equal(Sorted("state", "triesLeft", "nextTryAt", "hint"), Keys(new FaceCheckStatusDto()));

    [Fact]
    public void The_meta_part_the_app_sends_binds_to_the_keys_it_writes()
    {
        var meta = JsonSerializer.Deserialize<FaceMetaRequest>(
            """{"nonce":"n","deviceId":"d","integrityToken":"t","lens":"front","orientation":"portrait","stepTimingsMs":[900,1200],"location":{"lat":28.6,"lon":77.2,"accuracy":12,"mock":true},"landmarks":{"a":1}}""", Web)!;
        Assert.Equal("n", meta.Nonce);
        Assert.Equal("d", meta.DeviceId);
        Assert.Equal("t", meta.IntegrityToken);
        Assert.Equal("front", meta.Lens);
        Assert.Equal("portrait", meta.Orientation);
        Assert.Equal([900, 1200], meta.StepTimingsMs);
        Assert.Equal(28.6, meta.Location!.Lat);
        Assert.Equal(77.2, meta.Location.Lon);
        Assert.Equal(12, meta.Location.Accuracy);
        Assert.True(meta.Location.Mock);
        Assert.NotNull(meta.Landmarks);
        Assert.Equal("d", JsonSerializer.Deserialize<FaceSessionRequest>("""{"deviceId":"d"}""", Web)!.DeviceId);
    }

    [Fact]
    public void The_admin_list_row_and_page_keys_match_the_admin_app()
    {
        Assert.Equal(Sorted("id", "userId", "name", "homeCity", "flags", "ageSeconds", "state", "decision", "createdAt", "decidedAt"), Keys(new FaceReviewRowDto()));
        Assert.Equal(Sorted("items", "hasMore", "nextCursor"), Keys(new FaceReviewPageDto()));
    }

    [Fact]
    public void The_admin_detail_keys_match_the_admin_app_and_hold_no_secret()
    {
        var keys = Keys(new FaceReviewDetailDto());
        Assert.Equal(Sorted(
            "id", "userId", "name", "homeCity", "state", "decision", "decisionReason", "createdAt", "finishedAt", "decidedAt", "flags", "frameUrls",
            "photoUrls", "photoChecks", "protrusion", "urlExpiresInSeconds", "matchScore", "spoofScore", "challenge", "challengePassed", "integritySummary", "modelVersion",
            "location", "deviceAccounts", "duplicate", "triesToday"), keys);
        foreach (var banned in new[] { "embedding", "devicehash", "selfiepath", "framepaths", "phone" })
            Assert.DoesNotContain(keys, k => k.Contains(banned, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_admin_location_duplicate_summary_and_selfie_keys_match_the_admin_app()
    {
        Assert.Equal(Sorted("latitude", "longitude", "accuracyM", "mock", "ipCity"), Keys(new FaceLocationDto()));
        Assert.Equal(Sorted("userId", "name", "phoneMasked", "verified"), Keys(new FaceDuplicateDto()));
        Assert.Equal(Sorted("userId", "status", "verifiedAt", "approvedByAdminId", "approvedByName", "reset", "hasSelfie"), Keys(new FaceUserSummaryDto()));
        Assert.Equal(Sorted("url", "expiresInSeconds"), Keys(new FaceSelfieUrlDto()));
    }

    [Fact]
    public void The_two_admin_request_bodies_bind_from_the_keys_the_admin_app_sends()
    {
        Assert.Equal("blurry", JsonSerializer.Deserialize<FaceRejectRequest>("""{"reason":"blurry"}""", Web)!.Reason);
        Assert.Equal("look straight", JsonSerializer.Deserialize<FaceRetakeRequest>("""{"note":"look straight"}""", Web)!.Note);
    }

    [Fact]
    public void No_user_facing_face_dto_has_a_property_the_clients_do_not_read()
    {
        // A new property on a user DTO must be added to a key list above on purpose.
        foreach (var type in new[] { typeof(FaceStatusDto), typeof(FaceSessionDto), typeof(FaceAcceptedDto), typeof(FaceCheckStatusDto), typeof(FaceLastResultDto) })
            Assert.All(type.GetProperties(BindingFlags.Public | BindingFlags.Instance),
                p => Assert.DoesNotMatch("(?i)reason|score|latitude|longitude|device|url|path|embedding", p.Name));
    }
}
