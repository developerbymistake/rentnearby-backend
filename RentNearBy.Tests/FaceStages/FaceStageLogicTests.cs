using System.Text.Json;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Tests.FaceStages;

public class FaceStageLogicTests
{
    private static readonly FaceStageOptions O = new();

    public static DetectedFace Face(float x = 100, float y = 80, float w = 200, float h = 240, float score = 0.99f, float noseShift = 0f)
    {
        var eyeL = x + w * 0.3f;
        var eyeR = x + w * 0.7f;
        var mid = (eyeL + eyeR) / 2f;
        var nose = mid + noseShift * (eyeR - eyeL);
        return new DetectedFace(x, y, w, h, score, [new(eyeL, y + h * 0.35f), new(eyeR, y + h * 0.35f), new(nose, y + h * 0.55f), new(x + w * 0.35f, y + h * 0.75f), new(x + w * 0.65f, y + h * 0.75f)]);
    }

    public static FrameReading Frame(IReadOnlyList<DetectedFace>? faces = null, float sharp = 200, float bright = 120, float screen = 0, ulong hash = 0, int w = 480, int h = 640)
        => new(w, h, sharp, bright, screen, hash, faces ?? [Face()]);

    [Fact]
    public void A_clean_frame_passes_and_returns_its_one_face()
    {
        Assert.Null(FaceFrameQuality.JudgeFrame(Frame(), O, out var face));
        Assert.NotNull(face);
    }

    [Theory]
    [InlineData(0, FaceReasonCodes.NoFace)]
    [InlineData(2, FaceReasonCodes.MultiFace)]
    public void Face_count_decides_NoFace_and_MultiFace(int count, string reason)
        => Assert.Equal(reason, FaceFrameQuality.JudgeFrame(Frame(Enumerable.Range(0, count).Select(i => Face(x: 20 + i * 220)).ToList()), O, out _));

    [Fact]
    public void A_low_score_face_does_not_count_as_a_face_or_as_a_second_person()
    {
        Assert.Equal(FaceReasonCodes.NoFace, FaceFrameQuality.JudgeFrame(Frame([Face(score: 0.2f)]), O, out _));
        Assert.Null(FaceFrameQuality.JudgeFrame(Frame([Face(), Face(x: 300, score: 0.2f)]), O, out _));
    }

    [Theory]
    [InlineData(40f, 200f, 120f, FaceReasonCodes.SmallFace)]
    [InlineData(200f, 10f, 120f, FaceReasonCodes.Blurry)]
    [InlineData(200f, 200f, 10f, FaceReasonCodes.Dark)]
    [InlineData(200f, 200f, 250f, FaceReasonCodes.Dark)]
    public void Size_blur_and_light_each_have_their_own_reason(float faceEdge, float sharp, float bright, string reason)
        => Assert.Equal(reason, FaceFrameQuality.JudgeFrame(Frame([Face(w: faceEdge, h: faceEdge)], sharp, bright), O, out _));

    [Fact]
    public void A_second_person_in_any_frame_rejects_even_when_other_frames_are_good()
    {
        var frames = new[] { Frame(), Frame(), Frame([Face(), Face(x: 300)]) };
        Assert.Equal(FaceReasonCodes.MultiFace, FaceFrameQuality.Evaluate(frames, O).Reason);
    }

    [Fact]
    public void Enough_good_frames_pass_and_one_bad_frame_is_forgiven()
    {
        var quality = FaceFrameQuality.Evaluate([Frame(), Frame(sharp: 1), Frame()], O);
        Assert.Null(quality.Reason);
        Assert.Equal([0, 2], quality.Good);
        Assert.Null(quality.Faces[1]);
    }

    [Fact]
    public void Too_few_good_frames_reject_with_the_most_common_reason_and_ties_follow_priority()
    {
        Assert.Equal(FaceReasonCodes.Blurry, FaceFrameQuality.Evaluate([Frame(), Frame(sharp: 1), Frame(sharp: 1)], O).Reason);
        Assert.Equal(FaceReasonCodes.NoFace, FaceFrameQuality.Evaluate([Frame([]), Frame(bright: 5), Frame(sharp: 1)], O).Reason);
    }

    [Fact]
    public void Step_timings_must_be_one_plausible_duration_per_step()
    {
        string[] steps = ["blink", "turn_left"];
        Assert.True(FaceChallenge.TimingsPlausible(steps, [1200, 2500], O));
        Assert.False(FaceChallenge.TimingsPlausible(steps, null, O));
        Assert.False(FaceChallenge.TimingsPlausible(steps, [1200], O));
        Assert.False(FaceChallenge.TimingsPlausible(steps, [10, 2500], O));
        Assert.False(FaceChallenge.TimingsPlausible(steps, [1200, 90_000], O));
        Assert.False(FaceChallenge.TimingsPlausible([], [], O));
    }

    [Fact]
    public void A_turn_step_needs_a_head_turn_a_blink_only_challenge_does_not()
    {
        var still = new[] { Frame([Face(noseShift: 0.0f)]), Frame([Face(noseShift: 0.02f)]), Frame([Face(noseShift: 0.01f)]) };
        var turned = new[] { Frame([Face(noseShift: -0.2f)], hash: 1), Frame([Face(noseShift: 0f)], hash: 0xFFFF), Frame([Face(noseShift: 0.25f)], hash: 0xFFFF0000) };
        Assert.Equal(FaceReasonCodes.ChallengeFailed, FaceChallenge.Evaluate(["turn_left"], still.Select((f, i) => f with { DHash = (ulong)i << 20 }).ToList(), FaceFrameQuality.Evaluate(still, O), O));
        Assert.Null(FaceChallenge.Evaluate(["turn_left"], turned, FaceFrameQuality.Evaluate(turned, O), O));
        Assert.Null(FaceChallenge.Evaluate(["blink"], still.Select((f, i) => f with { DHash = (ulong)i << 20 }).ToList(), FaceFrameQuality.Evaluate(still, O), O));
    }

    [Fact]
    public void The_same_still_picture_repeated_is_not_a_live_head()
    {
        var same = new[] { Frame(hash: 0xABCD), Frame(hash: 0xABCD), Frame(hash: 0xABCC) };
        Assert.True(FaceChallenge.StillBundle(same, O));
        Assert.False(FaceChallenge.StillBundle([Frame(hash: 0), Frame(hash: ulong.MaxValue)], O));
        Assert.False(FaceChallenge.StillBundle([Frame()], O));
        Assert.Equal(FaceReasonCodes.ChallengeFailed, FaceChallenge.Evaluate(["blink"], same, FaceFrameQuality.Evaluate(same, O), O));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static string Landmarks(params (float Yaw, float Protrusion)[] frames)
        => "[" + string.Join(",", frames.Select(f =>
        {
            var nx = 0.5f + f.Yaw * 0.4f;
            return FormattableString.Invariant($"{{\"nose\":[{nx},0.5,{-f.Protrusion * 0.4f}],\"left\":[0.3,0.5,0.0],\"right\":[0.7,0.5,0.0]}}");
        })) + "]";

    [Fact]
    public void Phone_landmarks_parse_only_in_the_documented_shape()
    {
        Assert.Equal(2, FacePhoneLandmarks.Parse(Json(Landmarks((0, 0.3f), (0.2f, 0.3f))))!.Count);
        Assert.Null(FacePhoneLandmarks.Parse(null));
        Assert.Null(FacePhoneLandmarks.Parse(Json("[]")));
        Assert.Null(FacePhoneLandmarks.Parse(Json("{}")));
        Assert.Null(FacePhoneLandmarks.Parse(Json("[{\"nose\":[1,2],\"left\":[0,0,0],\"right\":[1,1,1]}]")));
        Assert.Null(FacePhoneLandmarks.Parse(Json("[{\"nose\":[\"a\",2,3],\"left\":[0,0,0],\"right\":[1,1,1]}]")));
    }

    [Fact]
    public void Phone_yaw_must_follow_the_yaw_seen_in_the_pictures_either_sign()
    {
        var faces = new DetectedFace?[] { Face(noseShift: -0.2f), Face(noseShift: 0f), Face(noseShift: 0.25f) };
        Assert.True(FacePhoneLandmarks.Consistent(FacePhoneLandmarks.Parse(Json(Landmarks((-0.2f, 0.3f), (0f, 0.3f), (0.25f, 0.3f)))), faces, O));
        Assert.True(FacePhoneLandmarks.Consistent(FacePhoneLandmarks.Parse(Json(Landmarks((0.2f, 0.3f), (0f, 0.3f), (-0.25f, 0.3f)))), faces, O));
        Assert.False(FacePhoneLandmarks.Consistent(FacePhoneLandmarks.Parse(Json(Landmarks((0.6f, 0.3f), (0f, 0.3f), (0.1f, 0.3f)))), faces, O));
    }

    [Fact]
    public void Missing_or_misaligned_landmarks_are_skipped_never_a_reject()
    {
        var faces = new DetectedFace?[] { Face(), Face(), Face() };
        Assert.Null(FacePhoneLandmarks.Consistent(null, faces, O));
        Assert.Null(FacePhoneLandmarks.Consistent(FacePhoneLandmarks.Parse(Json(Landmarks((0, 0.3f), (0.1f, 0.3f)))), faces, O));
        Assert.Equal(FlatnessState.Unknown, FacePhoneLandmarks.Flatness(null, O));
    }

    [Fact]
    public void A_head_with_no_nose_depth_is_flat_a_normal_head_is_solid()
    {
        Assert.Equal(FlatnessState.Flat, FacePhoneLandmarks.Flatness(FacePhoneLandmarks.Parse(Json(Landmarks((0, 0f), (0.2f, 0.01f), (-0.2f, 0f)))), O));
        Assert.Equal(FlatnessState.Solid, FacePhoneLandmarks.Flatness(FacePhoneLandmarks.Parse(Json(Landmarks((0, 0.3f), (0.2f, 0.25f), (-0.2f, 0.28f)))), O));
    }

    [Theory]
    [InlineData(0.9f, 0f, FlatnessState.Solid, false)]
    [InlineData(0.4f, 0f, FlatnessState.Solid, true)]
    [InlineData(0.55f, 0.9f, FlatnessState.Solid, true)]
    [InlineData(0.55f, 0.1f, FlatnessState.Flat, true)]
    [InlineData(0.55f, 0.1f, FlatnessState.Solid, false)]
    [InlineData(0.55f, 0.1f, FlatnessState.Unknown, false)]
    [InlineData(0.8f, 0.95f, FlatnessState.Flat, false)]
    public void The_model_decides_and_the_extra_signals_only_tip_a_borderline_score(float live, float screen, FlatnessState flat, bool rejects)
        => Assert.Equal(rejects, FaceSpoofRule.Rejects(live, screen, flat, O));

    [Fact]
    public void Cosine_and_best_match_use_every_frame_photo_pair()
    {
        float[] a = [1, 0, 0], b = [0, 1, 0], c = [1, 1, 0];
        Assert.Equal(0f, FaceEmbeddings.Cosine(a, b), 4);
        Assert.Equal(1f, FaceEmbeddings.Cosine(a, [5, 0, 0]), 4);
        Assert.Equal(0.7071f, FaceEmbeddings.Cosine(a, c), 3);
        Assert.Equal(-1f, FaceEmbeddings.Cosine(a, [1, 0]));
        Assert.Equal(0.7071f, FaceEmbeddings.BestMatch([a, b], [c]), 3);
    }

    [Fact]
    public void An_embedding_survives_the_bytea_round_trip_only_at_the_exact_length()
    {
        var v = Enumerable.Range(0, FaceEmbeddings.Dimensions).Select(i => i / 128f).ToArray();
        var bytes = FaceEmbeddings.ToBytes(v);
        Assert.Equal(FaceEmbeddings.ByteLength, bytes.Length);
        Assert.Equal(v, FaceEmbeddings.FromBytes(bytes));
        Assert.Null(FaceEmbeddings.FromBytes(bytes[..100]));
        Assert.Null(FaceEmbeddings.FromBytes(null));
    }

    [Fact]
    public void Option_ranges_are_checked_like_the_other_face_options()
    {
        Assert.Empty(FaceStageRules.Problems(new FaceStageOptions()));
        Assert.NotEmpty(FaceStageRules.Problems(new FaceStageOptions { RejectBelowMatch = 1.5f }));
        Assert.NotEmpty(FaceStageRules.Problems(new FaceStageOptions { DuplicateAbove = 0.1f, RejectBelowMatch = 0.4f }));
        Assert.NotEmpty(FaceStageRules.Problems(new FaceStageOptions { MinBrightness = 200, MaxBrightness = 100 }));
        Assert.NotEmpty(FaceStageRules.Problems(new FaceStageOptions { KeepFramesMax = 9 }));
        Assert.NotEmpty(FaceStageRules.Problems(new FaceStageOptions { DuplicateScanBudgetMs = 0 }));
    }
}
