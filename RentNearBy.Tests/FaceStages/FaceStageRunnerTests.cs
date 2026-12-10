using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Tests.FaceStages;

// The whole pipeline with fakes: stage order, Reject-vs-Error policy, flags only, and what a pass carries. No models, no network, no database.
public class FaceStageRunnerTests
{
    private sealed class Clock : IFaceStageClock
    {
        public readonly List<string> Stages = [];

        public IDisposable Stage(string name)
        {
            Stages.Add(name);
            return new Noop();
        }

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class Script
    {
        public Dictionary<byte, FrameReading> Readings = [];
        public HashSet<byte> Flat = [];
        public Dictionary<byte, float[]> Vectors = [];
        public float Live = 0.95f;
        public float MatchThreshold = 0.363f;
        public Exception? DetectThrows;
        public int DetectCalls, EmbedCalls;
    }

    private const byte Unreadable = 254;

    private sealed class FakeDecoder(Script script) : IFaceImageDecoder
    {
        public FaceImage Decode(byte[] jpeg, int maxEdgePx)
        {
            if (jpeg.Length == 0) throw new InvalidOperationException("not an image");
            if (jpeg[0] == Unreadable) throw new FaceImageInvalidException("test");
            var rgb = new byte[480 * 640 * 3];
            if (script.Flat.Contains(jpeg[0])) Array.Fill(rgb, (byte)128);
            else new Random(jpeg[0] * 7919).NextBytes(rgb);
            rgb[0] = jpeg[0];
            return new FaceImage(480, 640, rgb);
        }
    }

    private sealed class ScriptModels(Script s) : IFaceDetector, ISpoofClassifier, IFaceEmbedder, IFaceModelSet
    {
        public int Dimensions => FaceEmbeddings.Dimensions;
        public IFaceDetector Detector => this;
        public ISpoofClassifier Spoof => this;
        public IFaceEmbedder Embedder => this;
        public string ModelVersion => "v:abc";
        public string EmbeddingModel => "emb:abc";
        public float MatchThreshold => s.MatchThreshold;
        public float DuplicateThreshold => 0.5f;
        public IReadOnlyList<FaceModelInfo> Models => [];

        public IReadOnlyList<DetectedFace> Detect(FaceImage image)
        {
            s.DetectCalls++;
            if (s.DetectThrows is not null) throw s.DetectThrows;
            return s.Readings[image.Rgb[0]].Faces;
        }

        public SpoofScore Score(FaceImage image, DetectedFace face) => new(s.Live, 1);

        public float[] Embed(FaceImage image, DetectedFace face)
        {
            s.EmbedCalls++;
            return s.Vectors[image.Rgb[0]];
        }
    }

    private sealed class FakeIntegrity(IntegrityOutcome outcome) : IFaceIntegrityVerifier
    {
        public int Calls;

        public Task<IntegrityVerdict> VerifyAsync(string? token, string expectedNonce, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new IntegrityVerdict(outcome, "device"));
        }
    }

    private static Guid PhotoId(byte tag) => new(tag, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private sealed class FakePhotos(IReadOnlyList<byte[]> photos, bool throws = false) : IFaceProfilePhotos
    {
        public int Calls;

        public Task<IReadOnlyList<FaceProfilePhoto>> LoadAsync(Guid userId, int max, CancellationToken ct = default)
        {
            Calls++;
            return throws ? throw new FaceStageUnavailableException("photos")
                : Task.FromResult<IReadOnlyList<FaceProfilePhoto>>(photos.Select(b => new FaceProfilePhoto(PhotoId(b[0]), b)).ToList());
        }
    }

    private sealed class FakeIndex(Guid? hit = null, bool complete = true) : IFaceEmbeddingIndex
    {
        public IReadOnlyList<string>? Keys;
        public float Threshold;

        public Task<DuplicateScan> FindAsync(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, CancellationToken ct = default)
        {
            Keys = modelKeys;
            Threshold = threshold;
            return Task.FromResult(new DuplicateScan(hit, complete));
        }

        public void Add(Guid userId, string modelKey, float[] vector) { }
    }

    private static float[] Vec(float a, float b) => FaceEmbeddings.Normalised(Enumerable.Range(0, FaceEmbeddings.Dimensions).Select(i => i == 0 ? a : i == 1 ? b : 0f).ToArray());

    private sealed class Rig
    {
        public readonly Script Script = new();
        public readonly RecordingFacePhotoStore Store = new();
        public readonly Guid UserId = Guid.NewGuid();
        public readonly Guid CheckId = Guid.NewGuid();
        public IntegrityOutcome Integrity = IntegrityOutcome.Trusted;
        public IReadOnlyList<byte[]> Photos = [[200], [201], [202]];
        public bool PhotosThrow;
        public Guid? Duplicate;
        public bool DuplicateComplete = true;
        public FaceStageOptions Options = new();
        public FakeIntegrity? LastIntegrity;
        public FakePhotos? LastPhotos;
        public FakeIndex? LastIndex;
        public List<string> Paths = [];

        public Rig()
        {
            Script.Readings[1] = Frame(-0.2f, 1);
            Script.Readings[2] = Frame(0f, 2);
            Script.Readings[3] = Frame(0.25f, 3);
            Script.Vectors[1] = Vec(1, 0.1f);
            Script.Vectors[2] = Vec(1, 0.0f);
            Script.Vectors[3] = Vec(1, 0.2f);
            foreach (var p in new byte[] { 200, 201, 202 })
            {
                Script.Readings[p] = Frame(0f, p);
                Script.Vectors[p] = Vec(1, 0.05f);
            }
        }

        public static FrameReading Frame(float yaw, ulong hash)
            => new(480, 640, 200, 120, 0, hash << 20, [FaceStageLogicTests.Face(noseShift: yaw)]);

        public FaceWorkItem Item(string[]? steps = null, int[]? timings = null, bool location = true, string? payload = null, int frames = 3)
        {
            Paths = Enumerable.Range(1, frames).Select(i =>
            {
                var path = FacePhotoPaths.NewFrameId(UserId, CheckId);
                Store.Files[path] = [(byte)i];
                return path;
            }).ToList();
            steps ??= ["blink", "turn_left"];
            payload ??= JsonSerializer.Serialize(new
            {
                sessionId = Guid.NewGuid(), userId = UserId, nonce = "n1", frameHash = "ff00", steps, integrityToken = "tok", stepTimingsMs = timings ?? [1500, 2500], orientation = "portrait", landmarks = (object?)null, mock = false,
            });
            return new FaceWorkItem(CheckId, UserId, "k:1", string.Join(',', steps), 3, frames, Paths, "dev", location ? 26.9f : null, location ? 75.8f : null, 20, false, 1, DateTime.UtcNow, payload);
        }

        public FaceStageRunner Runner()
        {
            LastIntegrity = new FakeIntegrity(Integrity);
            LastPhotos = new FakePhotos(Photos, PhotosThrow);
            LastIndex = new FakeIndex(Duplicate, DuplicateComplete);
            return new FaceStageRunner(new ScriptModels(Script), new FakeDecoder(Script), LastIntegrity, Store, LastPhotos, LastIndex, Options, NullLogger<FaceStageRunner>.Instance);
        }
    }

    private static FaceStageOutcome.Rejected Rejected(FaceStageOutcome o) => Assert.IsType<FaceStageOutcome.Rejected>(o);

    [Fact]
    public async Task A_live_matching_head_passes_with_scores_embedding_and_frames_to_keep()
    {
        var rig = new Rig();
        var clock = new Clock();
        var outcome = await rig.Runner().RunAsync(rig.Item(), clock, default);
        var pass = Assert.IsType<FaceStageOutcome.Passed>(outcome).Data;
        Assert.True(pass.MatchScore > 0.9f);
        Assert.Equal(0.95f, pass.SpoofScore, 3);
        Assert.True(pass.ChallengePassed);
        Assert.False(pass.DuplicateFlag);
        Assert.Equal("v:abc", pass.ModelVersion);
        Assert.Equal("device", pass.IntegritySummary);
        Assert.Equal(FaceEmbeddings.ByteLength, pass.Embedding.Length);
        Assert.All(pass.KeepFramePaths, p => Assert.Contains(p, rig.Paths));
        Assert.True(pass.KeepFramePaths.Count is >= 1 and <= 3);
        Assert.Equal(["integrity", "read", "decode", "detect", "spoof", "photos", "embed", "duplicate"], clock.Stages);
        Assert.Equal(["emb:abc", "v:abc"], rig.LastIndex!.Keys);
        Assert.Equal(0.5f, rig.LastIndex.Threshold);
    }

    [Fact]
    public async Task The_kept_frames_start_with_the_matched_one_and_never_exceed_the_limit()
    {
        var readings = new[] { Rig.Frame(0, 1) with { Sharpness = 10 }, Rig.Frame(0, 2) with { Sharpness = 300 }, Rig.Frame(0, 3) with { Sharpness = 200 }, Rig.Frame(0, 4) with { Sharpness = 250 } };
        var keep = FaceStageRunner.KeepPaths(["a", "b", "c", "d"], readings, [0, 1, 2, 3], 2, 3);
        Assert.Equal(["c", "b", "d"], keep);
    }

    [Fact]
    public async Task A_missing_payload_is_Error_not_a_verdict_and_nothing_else_runs()
    {
        var rig = new Rig();
        var item = rig.Item();
        var outcome = Rejected(await rig.Runner().RunAsync(item with { PayloadJson = null }, new Clock(), default));
        Assert.Equal((FaceCheckStates.Error, FaceReasonCodes.PayloadGone), (outcome.State, outcome.ReasonCode));
        Assert.Equal(0, rig.LastIntegrity!.Calls);
        var other = Rejected(await rig.Runner().RunAsync(item with { UserId = Guid.NewGuid() }, new Clock(), default));
        Assert.Equal(FaceReasonCodes.PayloadGone, other.ReasonCode);
    }

    [Theory]
    [InlineData(false, 3, FaceReasonCodes.LocationMissing)]
    [InlineData(true, 1, FaceReasonCodes.FramesInvalid)]
    public async Task Cheap_facts_reject_before_any_call_or_picture(bool location, int frames, string reason)
    {
        var rig = new Rig();
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(location: location, frames: frames), new Clock(), default));
        Assert.Equal((FaceCheckStates.AutoRejected, reason), (outcome.State, outcome.ReasonCode));
        Assert.Equal(0, rig.LastIntegrity!.Calls);
        Assert.Equal(0, rig.Script.DetectCalls);
    }

    [Fact]
    public async Task Implausible_step_timings_reject_before_Google_is_asked()
    {
        var rig = new Rig();
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(timings: [5, 5]), new Clock(), default));
        Assert.Equal(FaceReasonCodes.ChallengeFailed, outcome.ReasonCode);
        Assert.Equal(0, rig.LastIntegrity!.Calls);
    }

    [Fact]
    public async Task An_untrusted_device_is_a_definite_reject_before_a_picture_is_read()
    {
        var rig = new Rig { Integrity = IntegrityOutcome.Untrusted };
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal((FaceCheckStates.AutoRejected, FaceReasonCodes.DeviceUntrusted), (outcome.State, outcome.ReasonCode));
        Assert.Equal(0, rig.Script.DetectCalls);
    }

    [Fact]
    public async Task Google_not_answering_is_a_transient_failure_never_DeviceUntrusted()
    {
        var rig = new Rig { Integrity = IntegrityOutcome.Unavailable };
        await Assert.ThrowsAsync<FaceStageUnavailableException>(() => rig.Runner().RunAsync(rig.Item(), new Clock(), default));
    }

    [Fact]
    public async Task A_frame_that_Cloudinary_no_longer_has_is_Error_not_a_verdict()
    {
        var rig = new Rig();
        var item = rig.Item();
        rig.Store.Files.TryRemove(rig.Paths[1], out _);
        var outcome = Rejected(await rig.Runner().RunAsync(item, new Clock(), default));
        Assert.Equal((FaceCheckStates.Error, FaceReasonCodes.FramesGone), (outcome.State, outcome.ReasonCode));
    }

    [Fact]
    public async Task A_model_or_decode_exception_propagates_so_the_worker_retries_once()
    {
        var rig = new Rig();
        rig.Script.DetectThrows = new InvalidOperationException("onnx");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        var poison = new Rig();
        var item = poison.Item();
        poison.Store.Files[poison.Paths[0]] = [];
        await Assert.ThrowsAsync<InvalidOperationException>(() => poison.Runner().RunAsync(item, new Clock(), default));
    }

    [Fact]
    public async Task A_frame_that_cannot_be_read_as_a_picture_is_a_verdict_and_an_unreadable_profile_photo_has_no_face()
    {
        var frame = new Rig();
        var item = frame.Item();
        frame.Store.Files[frame.Paths[1]] = [Unreadable];
        var outcome = Rejected(await frame.Runner().RunAsync(item, new Clock(), default));
        Assert.Equal((FaceCheckStates.AutoRejected, FaceReasonCodes.FramesInvalid), (outcome.State, outcome.ReasonCode));

        var photo = new Rig { Photos = [[Unreadable], [201], [202]] };
        var pass = Assert.IsType<FaceStageOutcome.Passed>(await photo.Runner().RunAsync(photo.Item(), new Clock(), default)).Data;
        Assert.Equal([PhotoId(Unreadable)], pass.NoFacePhotoIds);
        Assert.Empty(pass.NoMatchPhotoIds!);
    }

    [Fact]
    public async Task Quality_failures_reject_with_their_own_reason_codes()
    {
        var rig = new Rig();
        rig.Script.Flat.UnionWith([1, 2]);
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal((FaceCheckStates.AutoRejected, FaceReasonCodes.Blurry), (outcome.State, outcome.ReasonCode));
        Assert.Equal(0, rig.LastPhotos!.Calls);
    }

    [Fact]
    public async Task A_head_that_never_turns_fails_the_turn_challenge()
    {
        var rig = new Rig();
        for (byte i = 1; i <= 3; i++) rig.Script.Readings[i] = Rig.Frame(0.01f * i, i);
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal(FaceReasonCodes.ChallengeFailed, outcome.ReasonCode);
    }

    [Fact]
    public async Task A_low_liveness_score_is_SpoofSuspected_before_the_profile_photos_are_fetched()
    {
        var rig = new Rig();
        rig.Script.Live = 0.2f;
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal(FaceReasonCodes.SpoofSuspected, outcome.ReasonCode);
        Assert.Equal(0, rig.LastPhotos!.Calls);
    }

    [Fact]
    public async Task A_different_person_rejects_and_a_partial_miss_reaches_the_admin_flagged()
    {
        var rig = new Rig();
        foreach (var p in new byte[] { 200, 201, 202 }) rig.Script.Vectors[p] = Vec(-0.2f, 1);
        Assert.Equal(FaceReasonCodes.NoMatch, Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).ReasonCode);
        var part = new Rig();
        part.Script.Vectors[200] = Vec(-0.2f, 1);
        var pass = Assert.IsType<FaceStageOutcome.Passed>(await part.Runner().RunAsync(part.Item(), new Clock(), default)).Data;
        Assert.Equal([PhotoId(200)], pass.NoMatchPhotoIds);
    }

    [Fact]
    public async Task Only_the_photo_that_does_not_show_the_person_is_flagged()
    {
        var rig = new Rig();
        rig.Script.Vectors[201] = Vec(-0.2f, 1);
        rig.Script.Readings[202] = Rig.Frame(0, 202) with { Faces = [] };
        var pass = Assert.IsType<FaceStageOutcome.Passed>(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).Data;
        Assert.Equal([PhotoId(200), PhotoId(201), PhotoId(202)], pass.PhotoIds);
        Assert.Equal([PhotoId(201)], pass.NoMatchPhotoIds);
        Assert.Equal([PhotoId(202)], pass.NoFacePhotoIds);
        Assert.True(pass.MatchScore > 0.9f);
    }

    [Fact]
    public async Task Profile_photos_without_any_face_reject()
    {
        var rig = new Rig();
        foreach (var p in new byte[] { 200, 201, 202 }) rig.Script.Readings[p] = Rig.Frame(0, p) with { Faces = [] };
        Assert.Equal(FaceReasonCodes.NoMatch, Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).ReasonCode);
    }

    [Fact]
    public async Task A_group_photo_matches_through_a_face_of_comparable_size_even_when_it_is_not_the_largest()
    {
        var rig = new Rig();
        var embedded = await EmbedCallsWithSecondFace(rig, 0.5f);
        Assert.Equal(embedded.One + 1, embedded.Two);
    }

    [Fact]
    public async Task A_background_face_under_half_the_width_of_the_largest_does_not_count()
    {
        var rig = new Rig();
        var embedded = await EmbedCallsWithSecondFace(rig, 0.49f);
        Assert.Equal(embedded.One, embedded.Two);
    }

    // Embedder calls of one passing check, without and with a second face in the first profile photo.
    private static async Task<(int One, int Two)> EmbedCallsWithSecondFace(Rig rig, float widthShare)
    {
        Assert.IsType<FaceStageOutcome.Passed>(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        var one = rig.Script.EmbedCalls;
        var big = FaceStageLogicTests.Face(noseShift: 0f);
        rig.Script.Readings[200] = Rig.Frame(0, 200) with { Faces = [big, big with { Width = big.Width * widthShare }] };
        rig.Script.EmbedCalls = 0;
        Assert.IsType<FaceStageOutcome.Passed>(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        return (one, rig.Script.EmbedCalls);
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    public async Task Any_good_frame_of_another_person_fails_the_challenge(byte frame)
    {
        var rig = new Rig();
        rig.Script.Vectors[frame] = Vec(-0.2f, 1);
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal((FaceCheckStates.AutoRejected, FaceReasonCodes.ChallengeFailed), (outcome.State, outcome.ReasonCode));
    }

    [Fact]
    public async Task Phone_points_that_do_not_follow_the_picture_reject()
    {
        var rig = new Rig();
        object Point(double nx) => new { nose = new[] { nx, 0.5, 0.0 }, left = new[] { 0.3, 0.5, 0.0 }, right = new[] { 0.7, 0.5, 0.0 } };
        var item = rig.Item();
        var payload = System.Text.Json.Nodes.JsonNode.Parse(item.PayloadJson!)!;
        payload["landmarks"] = JsonSerializer.SerializeToNode(new[] { Point(0.9), Point(0.5), Point(0.55) });
        var outcome = Rejected(await rig.Runner().RunAsync(item with { PayloadJson = payload.ToJsonString() }, new Clock(), default));
        Assert.Equal(FaceReasonCodes.ChallengeFailed, outcome.ReasonCode);

        var none = new Rig();
        var without = Assert.IsType<FaceStageOutcome.Passed>(await none.Runner().RunAsync(none.Item(), new Clock(), default)).Data;
        Assert.Null(without.Protrusion);
        Assert.False(without.LandmarkMismatch);
    }

    [Fact]
    public async Task Fewer_than_two_profile_photos_at_stage_time_is_Error_not_NoMatch()
    {
        var rig = new Rig { Photos = [[200]] };
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal((FaceCheckStates.Error, FaceReasonCodes.PhotosGone), (outcome.State, outcome.ReasonCode));
    }

    [Fact]
    public async Task A_failed_profile_photo_fetch_is_transient_not_a_verdict()
    {
        var rig = new Rig { PhotosThrow = true };
        await Assert.ThrowsAsync<FaceStageUnavailableException>(() => rig.Runner().RunAsync(rig.Item(), new Clock(), default));
    }

    [Fact]
    public async Task A_duplicate_is_a_flag_on_a_pass_never_a_reject()
    {
        var other = Guid.NewGuid();
        var rig = new Rig { Duplicate = other };
        var pass = Assert.IsType<FaceStageOutcome.Passed>(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).Data;
        Assert.True(pass.DuplicateFlag);
        Assert.Equal(other, pass.DuplicateOfUserId);
    }

    [Fact]
    public async Task An_incomplete_duplicate_scan_still_passes_without_a_flag()
    {
        var rig = new Rig { Duplicate = null, DuplicateComplete = false };
        var pass = Assert.IsType<FaceStageOutcome.Passed>(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).Data;
        Assert.False(pass.DuplicateFlag);
    }

    [Fact]
    public async Task The_thresholds_come_from_options_not_from_constants()
    {
        var rig = new Rig();
        rig.Script.MatchThreshold = 0.9999f;
        Assert.Equal(FaceReasonCodes.NoMatch, Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default)).ReasonCode);
        var loose = new Rig();
        loose.Script.Live = 0.45f;
        loose.Options.RejectBelowSpoof = 0.4f;
        loose.Options.SpoofSoftBand = 0f;
        Assert.IsType<FaceStageOutcome.Passed>(await loose.Runner().RunAsync(loose.Item(), new Clock(), default));
    }

    [Fact]
    public async Task Every_reject_carries_the_model_version_and_a_reason_the_row_can_hold()
    {
        var rig = new Rig { Integrity = IntegrityOutcome.Untrusted };
        var outcome = Rejected(await rig.Runner().RunAsync(rig.Item(), new Clock(), default));
        Assert.Equal("v:abc", outcome.ModelVersion);
        Assert.True(outcome.ReasonCode.Length <= FaceCheckFinish.ReasonMax);
        Assert.True(FaceCheckFinish.IsRejectState(outcome.State));
    }

    [Fact]
    public void Every_reason_code_fits_the_column_and_is_unique()
    {
        var codes = typeof(FaceReasonCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.All(codes, c => Assert.InRange(c.Length, 1, FaceCheckFinish.ReasonMax));
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }
}
