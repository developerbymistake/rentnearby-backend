using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Tests.FaceStages;

// Play Integrity verdicts, user notices, the stage SQL text, the payload parse, the decoder and the option binding.
public class FaceStageEdgesTests
{
    private const string Package = "com.rentnearby.rentnearby";
    private static readonly DateTime Now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] CertBytes = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly string CertB64 = Convert.ToBase64String(CertBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static readonly string CertHex = string.Join(":", CertBytes.Select(b => b.ToString("X2")));

    private static JsonElement Payload(string nonce = "N1", string package = Package, string recognition = "PLAY_RECOGNIZED", string cert = "", string[]? device = null, long? millis = null)
    {
        cert = cert.Length == 0 ? CertB64 : cert;
        device ??= ["MEETS_BASIC_INTEGRITY", "MEETS_DEVICE_INTEGRITY"];
        var ts = millis ?? new DateTimeOffset(Now.AddMinutes(-1)).ToUnixTimeMilliseconds();
        return JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            requestDetails = new { requestPackageName = package, nonce, timestampMillis = ts.ToString() },
            appIntegrity = new { appRecognitionVerdict = recognition, packageName = package, certificateSha256Digest = new[] { cert } },
            deviceIntegrity = new { deviceRecognitionVerdict = device },
        })).RootElement.Clone();
    }

    private static IntegrityVerdict Judge(JsonElement payload, string level = "MEETS_DEVICE_INTEGRITY", string nonce = "N1")
        => PlayIntegrityEvaluator.Evaluate(payload, nonce, Package, new HashSet<string> { PlayIntegrityEvaluator.Normalise(CertHex) }, level, Now, TimeSpan.FromMinutes(30));

[Theory]
    [InlineData("ab-_cd", "ab-_cd=", IntegrityOutcome.Trusted)]
    [InlineData("ab-_cd", "ab+/cd==", IntegrityOutcome.Trusted)]
    [InlineData("ab-_cd", "ab-_ce", IntegrityOutcome.Untrusted)]
    public void Nonce_PaddingAndAlphabetDoNotMatter_TheBytesDo(string sent, string returned, IntegrityOutcome expected)
        => Assert.Equal(expected, PlayIntegrityEvaluator.Evaluate(Payload(nonce: returned, cert: PlayIntegrityEvaluator.Normalise(CertHex), device: ["MEETS_DEVICE_INTEGRITY"]), sent, Package,
            new HashSet<string> { PlayIntegrityEvaluator.Normalise(CertHex) }, "MEETS_DEVICE_INTEGRITY", Now, TimeSpan.FromMinutes(30)).Outcome);

        [Fact]
    public void A_recognised_app_on_a_device_with_our_nonce_and_certificate_is_trusted()
    {
        var verdict = Judge(Payload());
        Assert.Equal(IntegrityOutcome.Trusted, verdict.Outcome);
        Assert.Equal("device", verdict.Summary);
    }

    [Fact]
    public void Hex_fingerprints_from_config_equal_the_base64url_digest_Play_reports()
    {
        Assert.Equal(CertB64, PlayIntegrityEvaluator.Normalise(CertHex));
        Assert.Equal(CertB64, PlayIntegrityEvaluator.Normalise(CertB64 + "=="));
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("package")]
    [InlineData("recognition")]
    [InlineData("certificate")]
    [InlineData("device")]
    [InlineData("age")]
    public void Each_failed_part_of_the_verdict_is_a_definite_Untrusted(string broken)
    {
        var payload = broken switch
        {
            "nonce" => Payload(nonce: "OTHER"),
            "package" => Payload(package: "com.evil.app"),
            "recognition" => Payload(recognition: "UNRECOGNIZED_VERSION"),
            "certificate" => Payload(cert: "AAAA"),
            "device" => Payload(device: ["MEETS_BASIC_INTEGRITY"]),
            _ => Payload(millis: new DateTimeOffset(Now.AddHours(-3)).ToUnixTimeMilliseconds()),
        };
        Assert.Equal(IntegrityOutcome.Untrusted, Judge(payload).Outcome);
    }

    [Fact]
    public void The_strong_level_needs_the_strong_label_and_the_device_level_accepts_either()
    {
        Assert.Equal(IntegrityOutcome.Untrusted, Judge(Payload(), "MEETS_STRONG_INTEGRITY").Outcome);
        Assert.Equal(IntegrityOutcome.Trusted, Judge(Payload(device: ["MEETS_DEVICE_INTEGRITY", "MEETS_STRONG_INTEGRITY"]), "MEETS_STRONG_INTEGRITY").Outcome);
        Assert.Equal(IntegrityOutcome.Trusted, Judge(Payload(device: ["MEETS_STRONG_INTEGRITY"])).Outcome);
    }

    [Fact]
    public void No_configured_certificate_digest_never_trusts_anything_and_a_standard_request_hash_also_binds()
    {
        Assert.Equal(IntegrityOutcome.Untrusted, PlayIntegrityEvaluator.Evaluate(Payload(), "N1", Package, new HashSet<string>(), "MEETS_DEVICE_INTEGRITY", Now, TimeSpan.FromMinutes(30)).Outcome);
        var standard = JsonDocument.Parse(Payload().GetRawText().Replace("\"nonce\"", "\"requestHash\"")).RootElement.Clone();
        Assert.Equal(IntegrityOutcome.Trusted, Judge(standard).Outcome);
    }

    [Fact]
    public async Task The_client_treats_a_missing_token_as_untrusted_and_an_unconfigured_one_as_no_answer()
    {
        var empty = new PlayIntegrityOptions(string.Empty, null, null, [], 1800);
        var client = new PlayIntegrityClient(empty, "MEETS_DEVICE_INTEGRITY", Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayIntegrityClient>.Instance);
        Assert.Equal(IntegrityOutcome.Untrusted, (await client.VerifyAsync(null, "n")).Outcome);
        Assert.Equal(IntegrityOutcome.Untrusted, (await client.VerifyAsync(new string('x', 30_000), "n")).Outcome);
        Assert.Equal(IntegrityOutcome.Unavailable, (await client.VerifyAsync("tok", "n")).Outcome);
        Assert.Equal(IntegrityOutcome.Trusted, (await new BypassFaceIntegrityVerifier().VerifyAsync(null, "n")).Outcome);
    }

    [Fact]
    public void Integrity_options_fall_back_to_play_billing_and_app_links_and_ignore_the_placeholder_fingerprint()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PlayBilling:PackageName"] = Package, ["PlayBilling:ServiceAccountJsonPath"] = "sa.json",
            ["AppLinks:Sha256Fingerprints:0"] = CertHex, ["AppLinks:Sha256Fingerprints:1"] = "PUT_REAL_SHA256_FINGERPRINT_FROM_PLAY_CONSOLE_HERE",
        }).Build();
        var o = PlayIntegrityOptions.From(config);
        Assert.Equal(Package, o.PackageName);
        Assert.Equal([CertHex], o.CertDigests);
        Assert.True(o.IsConfigured);
        Assert.False(PlayIntegrityOptions.From(new ConfigurationBuilder().Build()).IsConfigured);
    }

    [Fact]
    public void Every_reject_notice_has_the_same_generic_words_with_no_reason_how_or_promise()
    {
        var user = Guid.NewGuid();
        var check = Guid.NewGuid();
        var texts = new[] { FaceNoticeCopy.NotPassed(user, check), FaceNoticeCopy.Rejected(user, check), FaceNoticeCopy.Retake(user, check) };
        Assert.All(texts, t => Assert.Equal("We could not verify you. Please try again.", t.Body));
        var all = new[] { FaceNoticeCopy.NotPassedBody, FaceNoticeCopy.UnderReviewBody, FaceNoticeCopy.VerifiedBody, FaceNoticeCopy.AdminBody(3), FaceNoticeCopy.Title };
        foreach (var word in new[] { "blink", "turn", "spoof", "match", "live", "location", "device", "integrity", "photo does not", "guarantee", "within", "up to a day", " AI " })
            Assert.All(all, text => Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Notices_use_the_face_types_the_face_route_and_one_key_per_check_and_kind()
    {
        var user = Guid.NewGuid();
        var check = Guid.NewGuid();
        var review = FaceNoticeCopy.UnderReview(user, check);
        Assert.Equal(NotificationTypes.FaceUnderReview, review.Type);
        Assert.Equal(UserNotificationRoutes.FaceVerify, review.Route);
        Assert.Equal(user, review.UserId);
        Assert.Equal(FaceNoticeCopy.Key(check, NotificationTypes.FaceUnderReview), review.Key);
        Assert.NotEqual(FaceNoticeCopy.NotPassed(user, check).Key, review.Key);
        Assert.InRange(review.Key.Length, 1, 120);
        Assert.Equal(FaceNoticeCopy.NotPassed(user, check).Key, FaceNoticeCopy.NotPassed(user, check).Key);
    }

    [Fact]
    public void The_five_notice_types_and_the_admin_push_have_wire_values_and_are_traveller_only()
    {
        Assert.Equal(["face_not_passed", "face_under_review", "face_verified", "face_rejected", "face_retake"], NotificationTypes.FaceNoticeKinds.Select(NotificationTypes.ToWireValue));
        Assert.Equal("face_review_waiting", NotificationTypes.ToWireValue(NotificationTypes.FaceReviewWaiting));
        Assert.All(NotificationTypes.FaceNoticeKinds, t => Assert.True(TravellerOnly.IsTravellerPush(t, null)));
        Assert.True(TravellerOnly.IsTravellerPush("x", UserNotificationRoutes.FaceVerify));
        Assert.Equal("/admin/face-reviews", AdminNotificationRoutes.FaceReviews);
    }

    [Fact]
    public void The_listener_notifies_a_pass_and_a_reject_and_stays_silent_for_an_Error()
    {
        var user = Guid.NewGuid();
        var check = Guid.NewGuid();
        Assert.Equal(NotificationTypes.FaceUnderReview, FaceStageListener.NoticeFor(FaceCheckStates.AwaitingAdmin, user, check)!.Type);
        Assert.Equal(NotificationTypes.FaceNotPassed, FaceStageListener.NoticeFor(FaceCheckStates.AutoRejected, user, check)!.Type);
        Assert.Null(FaceStageListener.NoticeFor(FaceCheckStates.Error, user, check));
        Assert.Null(FaceStageListener.NoticeFor(FaceCheckStates.Approved, user, check));
    }

    [Fact]
    public void The_admin_push_text_carries_the_count_and_fires_only_for_a_backlog()
    {
        Assert.Equal("1 photo check is waiting for review.", FaceNoticeCopy.AdminBody(1));
        Assert.Equal("12 photo checks are waiting for review.", FaceNoticeCopy.AdminBody(12));
        Assert.False(FaceReviewAdminPush.ShouldPush(0));
        Assert.True(FaceReviewAdminPush.ShouldPush(1));
        Assert.Equal("face:adminpush", FaceReviewAdminPush.ThrottleKey);
    }

    [Fact]
    public void The_waiting_count_reads_only_the_capped_review_queue()
    {
        Assert.Contains("'AwaitingAdmin'", FaceStageSql.WaitingCountSql);
        Assert.Contains("LIMIT 999", FaceStageSql.WaitingCountSql);
        Assert.Contains("\"Embedding\" IS NOT NULL", FaceStageSql.EmbeddingsSql);
        Assert.Contains("\"FaceVerifications\"", FaceStageSql.EmbeddingsSql);
        Assert.Contains("ORDER BY \"Rank\", \"UserId\"", FaceStageSql.EmbeddingsSql);
        Assert.Contains("LIMIT @max", FaceStageSql.EmbeddingsSql);
        Assert.Contains("'AwaitingAdmin'", FaceStageListener.EmbeddingSql);
    }

    private static FaceWorkItem Item(Guid user, string? payload)
        => new(Guid.NewGuid(), user, "k:1", "blink,turn_left", 3, 3, ["a", "b", "c"], "dev", 26.9f, 75.8f, 20, false, 1, DateTime.UtcNow, payload);

    [Theory]
    [InlineData(400, IntegrityOutcome.Untrusted)]
    [InlineData(401, IntegrityOutcome.Unavailable)]
    [InlineData(403, IntegrityOutcome.Unavailable)]
    [InlineData(404, IntegrityOutcome.Unavailable)]
    [InlineData(429, IntegrityOutcome.Unavailable)]
    [InlineData(500, IntegrityOutcome.Unavailable)]
    [InlineData(503, IntegrityOutcome.Unavailable)]
    public void Only_an_undecodable_token_is_a_verdict_other_google_failures_are_no_answer(int status, IntegrityOutcome expected)
        => Assert.Equal(expected, PlayIntegrityClient.Failure((System.Net.HttpStatusCode)status).Outcome);

    [Fact]
    public void The_payload_of_the_API_becomes_a_job_with_the_integrity_nonce_recomputed_from_the_session()
    {
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { sessionId = session, userId = user, nonce = "abc", frameHash = "ff00", steps = new[] { "blink", "turn_left" }, integrityToken = "tok", stepTimingsMs = new[] { 1000, 2000 }, orientation = "portrait", landmarks = new[] { new { nose = new[] { 0.5, 0.5, -0.1 }, left = new[] { 0.3, 0.5, 0 }, right = new[] { 0.7, 0.5, 0 } } }, mock = false });
        var job = FaceStageJob.From(Item(user, json), json)!;
        Assert.Equal(FaceRules.IntegrityRequestHash(FaceRules.IntegrityNonce("abc", user, session), "ff00"), job.ExpectedNonce);
        Assert.Equal(["blink", "turn_left"], job.Steps);
        Assert.Equal([1000, 2000], job.StepTimingsMs);
        Assert.Equal("tok", job.IntegrityToken);
        Assert.True(job.HasLocation);
        Assert.NotNull(FacePhoneLandmarks.Parse(job.Landmarks));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"userId\":\"x\"}")]
    public void A_missing_or_unreadable_payload_gives_no_job(string? json) => Assert.Null(FaceStageJob.From(Item(Guid.NewGuid(), json), json));

    [Fact]
    public void A_payload_without_a_frame_hash_gives_no_job()
    {
        var user = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { sessionId = Guid.NewGuid(), userId = user, nonce = "abc", steps = new[] { "blink" } });
        Assert.Null(FaceStageJob.From(Item(user, json), json));
    }

    [Fact]
    public void A_payload_of_another_user_gives_no_job()
    {
        var json = JsonSerializer.Serialize(new { sessionId = Guid.NewGuid(), userId = Guid.NewGuid(), nonce = "abc", frameHash = "ff00", steps = new[] { "blink" } });
        Assert.Null(FaceStageJob.From(Item(Guid.NewGuid(), json), json));
    }

    [Fact]
    public void A_row_without_a_stored_location_has_no_location_in_the_job()
    {
        var user = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { sessionId = Guid.NewGuid(), userId = user, nonce = "abc", frameHash = "ff00", steps = new[] { "blink" } });
        Assert.False(FaceStageJob.From(Item(user, json) with { Latitude = null }, json)!.HasLocation);
    }

    [Fact]
    public void The_decoder_reads_a_jpeg_turns_it_upright_and_caps_the_long_edge()
    {
        using var source = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(400, 200, new SixLabors.ImageSharp.PixelFormats.Rgb24(200, 100, 50));
        using var buffer = new MemoryStream();
        SixLabors.ImageSharp.ImageExtensions.SaveAsJpeg(source, buffer);
        var image = new FaceImageDecoder().Decode(buffer.ToArray(), 100);
        Assert.Equal((100, 50), (image.Width, image.Height));
        Assert.Equal(image.Width * image.Height * 3, image.Rgb.Length);
        Assert.InRange(image.Rgb[0], 190, 210);
        Assert.Throws<FaceImageInvalidException>(() => new FaceImageDecoder().Decode([1, 2, 3, 4], 100));
        byte[] fourComponents = [0xFF, 0xD8, 0xFF, 0xC0, 0, 20, 8, 0, 8, 0, 8, 4, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0, 4, 0x11, 0, 0xFF, 0xD9];
        Assert.Throws<FaceImageInvalidException>(() => new FaceImageDecoder().Decode(fourComponents, 100));
        Assert.Throws<FaceImageInvalidException>(() => new FaceImageDecoder().Decode([0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 3, 4, 5, 6], 100));
    }

    [Fact]
    public void A_picture_that_declares_more_than_the_pixel_cap_is_refused_before_it_is_decoded()
    {
        using var source = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(6100, 6100, new SixLabors.ImageSharp.PixelFormats.Rgb24(1, 2, 3));
        using var buffer = new MemoryStream();
        SixLabors.ImageSharp.ImageExtensions.SaveAsJpeg(source, buffer);
        Assert.True(6100L * 6100 > FaceImageDecoder.MaxPixels);
        Assert.Throws<FaceImageInvalidException>(() => new FaceImageDecoder().Decode(buffer.ToArray(), 100));
    }

    [Fact]
    public async Task The_duplicate_index_that_never_loaded_gives_no_answer_instead_of_an_empty_index()
    {
        var index = new FaceEmbeddingIndexService(new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider().GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            new FaceStageOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<FaceEmbeddingIndexService>.Instance);
        await Assert.ThrowsAsync<FaceStageUnavailableException>(() => index.FindAsync(new float[FaceEmbeddings.Dimensions], ["m"], Guid.NewGuid(), 0.9f));
        await Assert.ThrowsAsync<FaceStageUnavailableException>(() => index.FindAsync(new float[FaceEmbeddings.Dimensions], ["m"], Guid.NewGuid(), 0.9f));
    }

    [Fact]
    public void Stage_options_bind_from_the_Face_section_and_keep_their_defaults_otherwise()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Face:RejectBelowMatch"] = "0.42", ["Face:DuplicateScanBudgetMs"] = "99" }).Build();
        var o = FaceStageOptionsBinder.From(config);
        Assert.Equal(0.42f, o.RejectBelowMatch);
        Assert.Equal(99, o.DuplicateScanBudgetMs);
        Assert.Equal(new FaceStageOptions().RejectBelowSpoof, o.RejectBelowSpoof);
    }

    [Fact]
    public void The_pipeline_reads_no_threshold_from_a_constant()
    {
        var root = RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();
        var runner = File.ReadAllText(Path.Combine(root, "RentNearBy.Infrastructure", "Services", "FaceStages", "FaceStageRunner.cs"));
        Assert.DoesNotContain("0.363", runner);
        Assert.DoesNotContain("const float", runner);
        Assert.DoesNotContain("const double", runner);
    }
}
