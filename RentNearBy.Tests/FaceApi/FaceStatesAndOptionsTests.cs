using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.FaceApi;

public class FaceStatesAndOptionsTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EveryInternalState_MapsIntoTheUserVocabulary()
    {
        foreach (var state in FaceCheckStates.All) Assert.Contains(FaceUserStates.Of(state), FaceUserStates.All);
        Assert.Equal(FaceUserStates.Checking, FaceUserStates.Of(FaceCheckStates.Queued));
        Assert.Equal(FaceUserStates.Checking, FaceUserStates.Of(FaceCheckStates.Running));
        Assert.Equal(FaceUserStates.Review, FaceUserStates.Of(FaceCheckStates.AwaitingAdmin));
        Assert.Equal(FaceUserStates.Verified, FaceUserStates.Of(FaceCheckStates.Approved));
        Assert.Equal(FaceUserStates.TryAgain, FaceUserStates.Of(FaceCheckStates.Error));
        Assert.Equal(FaceUserStates.TryAgain, FaceUserStates.Of("SomethingNew"));
    }

    [Fact]
    public void EveryReject_IsOneAnswer()
    {
        var rejects = new[] { FaceCheckStates.AutoRejected, FaceCheckStates.AdminRejected, FaceCheckStates.Retake };
        Assert.Single(rejects.Select(FaceUserStates.Of).Distinct());
        Assert.Equal(FaceUserStates.NotPassed, FaceUserStates.Of(FaceCheckStates.AutoRejected));
        Assert.DoesNotContain(FaceUserStates.All, v => v.Contains("Spoof") || v.Contains("Match") || v.Contains("Blur") || v.Contains("Device") || v.Contains("Challenge"));
    }

    [Fact]
    public void ErrorAndRetake_DoNotUseUpATry()
    {
        Assert.False(FaceUserStates.CountsAsTry(FaceCheckStates.Error));
        Assert.False(FaceUserStates.CountsAsTry(FaceCheckStates.Retake));
        foreach (var s in new[] { FaceCheckStates.Queued, FaceCheckStates.Running, FaceCheckStates.AutoRejected, FaceCheckStates.AwaitingAdmin, FaceCheckStates.Approved, FaceCheckStates.AdminRejected })
            Assert.True(FaceUserStates.CountsAsTry(s));
    }

    [Fact]
    public void Tries_RollingWindow()
    {
        Assert.Equal((3, (DateTime?)null), FaceTries.Compute([], 3, Now));
        Assert.Equal(2, FaceTries.Compute([Now.AddHours(-1)], 3, Now).Left);
        var full = FaceTries.Compute([Now.AddHours(-1), Now.AddHours(-5), Now.AddHours(-20)], 3, Now);
        Assert.Equal(0, full.Left);
        Assert.Equal(Now.AddHours(-20) + FaceTries.Window, full.NextTryAt);
        // Outside the window does not count.
        Assert.Equal(3, FaceTries.Compute([Now.AddHours(-25), Now.AddHours(-30)], 3, Now).Left);
        var over = FaceTries.Compute([Now.AddHours(-2), Now.AddHours(-3), Now.AddHours(-4), Now.AddHours(-5)], 3, Now);
        Assert.Equal(Now.AddHours(-4) + FaceTries.Window, over.NextTryAt);
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("production", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("Staging", false)]
    [InlineData("Development", false)]
    public void LoadTestBypass_IsRefusedInProduction(string? env, bool refused)
    {
        var problems = FaceOptionsRules.Problems(new FaceOptions { LoadTestBypassIntegrity = true }, env);
        Assert.Equal(refused, problems.Any(p => p.Contains("LoadTestBypassIntegrity")));
    }

    [Fact]
    public void Defaults_AreValid_AndBypassOffNeedsNoEnvironment()
    {
        Assert.Empty(FaceOptionsRules.Problems(new FaceOptions(), "Production"));
        Assert.False(new FaceOptions().Enabled);
        Assert.Equal(FaceRoles.Api, new FaceOptions().Role);
        Assert.False(new FaceOptions().LoadTestBypassIntegrity);
    }

    [Theory]
    [InlineData("api", true, false)]
    [InlineData("worker", false, true)]
    [InlineData("both", true, true)]
    public void Roles(string role, bool api, bool worker)
    {
        Assert.Equal(api, FaceRoles.RunsApi(role));
        Assert.Equal(worker, FaceRoles.RunsWorker(role));
    }

    [Fact]
    public void BadValues_AreReported()
    {
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { Role = "boss" }, "Staging"), p => p.Contains("Face:Role"));
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { FrameMin = 5, FrameMax = 3 }, "Staging"), p => p.Contains("FrameMin"));
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { FrameMaxBytes = 5 * 1024 * 1024 }, "Staging"), p => p.Contains("FrameMaxBytes"));
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { TriesPerDay = 0 }, "Staging"), p => p.Contains("limits"));
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { NonceTtlSeconds = 400 }, "Staging"), p => p.Contains("Ttl"));
        Assert.Contains(FaceOptionsRules.Problems(new FaceOptions { DeviceSalt = " " }, "Staging"), p => p.Contains("DeviceSalt"));
    }

    [Theory]
    [InlineData(SocialErrorTypes.FaceFramesInvalid, 400)]
    [InlineData(SocialErrorTypes.FaceLocationMissing, 400)]
    [InlineData(SocialErrorTypes.FaceAlreadyVerified, 409)]
    [InlineData(SocialErrorTypes.FaceAttemptActive, 409)]
    [InlineData(SocialErrorTypes.FaceSessionExpired, 409)]
    [InlineData(SocialErrorTypes.FaceTriesExhausted, 429)]
    [InlineData(SocialErrorTypes.FaceBusy, 503)]
    [InlineData(SocialErrorTypes.FaceDisabled, 503)]
    public void ErrorTypes_StatusesArePinned(string type, int status)
    {
        Assert.Equal(status, SocialErrorTypes.StatusOf(type));
        Assert.Contains(type, SocialErrorTypes.All);
    }

    [Fact]
    public void ErrorMessages_AreGenericAndMakeNoPromise()
    {
        string[] faceTypes =
        [
            SocialErrorTypes.FaceFramesInvalid, SocialErrorTypes.FaceLocationMissing, SocialErrorTypes.FaceAlreadyVerified, SocialErrorTypes.FaceAttemptActive,
            SocialErrorTypes.FaceSessionExpired, SocialErrorTypes.FaceTriesExhausted, SocialErrorTypes.FaceBusy, SocialErrorTypes.FaceDisabled,
        ];
        string[] banned = ["spoof", "liveness", "blink", "blur", "dark", "match", "model", "integrity", "device", "nonce", "frame", "duplicate", "guarantee", "always", "never", "instant"];
        foreach (var type in faceTypes)
        {
            var message = SocialErrorTypes.MessageOf(type);
            Assert.False(string.IsNullOrWhiteSpace(message));
            foreach (var word in banned) Assert.DoesNotContain(word, message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("We could not verify you. Please try again.", SocialErrorTypes.MessageOf(SocialErrorTypes.FaceFramesInvalid));
    }

    [Fact]
    public void FaceHints_MapOnlyAutoRejectedQualityMatchAndDeviceReasons()
    {
        var codes = typeof(FaceReasonCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        var mapped = new Dictionary<string, string>
        {
            [FaceReasonCodes.NoFace] = FaceHints.FaceNotClear, [FaceReasonCodes.SmallFace] = FaceHints.FaceNotClear,
            [FaceReasonCodes.Dark] = FaceHints.PictureNotClear, [FaceReasonCodes.Blurry] = FaceHints.PictureNotClear,
            [FaceReasonCodes.MultiFace] = FaceHints.MoreThanOneFace, [FaceReasonCodes.NoMatch] = FaceHints.PhotosNoMatch,
            [FaceReasonCodes.DeviceUntrusted] = FaceHints.AppNotConfirmed,
        };
        foreach (var code in codes)
        {
            Assert.Equal(mapped.GetValueOrDefault(code), FaceHints.Of(FaceCheckStates.AutoRejected, code));
            foreach (var state in new[] { FaceCheckStates.AdminRejected, FaceCheckStates.Retake, FaceCheckStates.Error, FaceCheckStates.Approved, FaceCheckStates.AwaitingAdmin, FaceCheckStates.Queued })
                Assert.Null(FaceHints.Of(state, code));
        }
        Assert.Null(FaceHints.Of(FaceCheckStates.AutoRejected, null));
        Assert.Null(FaceHints.Of(FaceCheckStates.AutoRejected, "Unknown"));
    }

    [Fact]
    public void FaceResult_RoundTrips_WithTheHintAndNoRawReason()
    {
        var user = Guid.NewGuid();
        var encoded = new FaceResult(user, FaceUserStates.NotPassed, 2, Now, FaceHints.PhotosNoMatch).Encode();
        var back = FaceResult.Decode(encoded)!;
        Assert.Equal((user, FaceUserStates.NotPassed, 2, (DateTime?)Now, FaceHints.PhotosNoMatch), (back.UserId, back.State, back.TriesLeft, back.NextTryAt, back.Hint));
        Assert.DoesNotContain("reason", encoded, StringComparison.OrdinalIgnoreCase);
        Assert.Null(FaceResult.Decode($"{{\"U\":\"{user}\",\"S\":\"NotPassed\",\"T\":1}}")!.Hint);
        Assert.Null(FaceResult.Decode($"{{\"U\":\"{user}\",\"S\":\"NotPassed\",\"T\":1,\"H\":\"SpoofSuspected\"}}")!.Hint);
        Assert.Null(FaceResult.Decode(null));
        Assert.Null(FaceResult.Decode("not json"));
        Assert.Null(FaceResult.Decode($"{{\"U\":\"{user}\",\"S\":\"Spoofed\",\"T\":1}}"));
        Assert.Null(FaceResult.Decode($"{{\"U\":\"{Guid.Empty}\",\"S\":\"Checking\",\"T\":1}}"));
    }

    [Fact]
    public void RedisKeys_AreStable()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Assert.Equal("face:res:11111111222233334444555555555555", FaceKeys.Result(id));
        Assert.StartsWith("face:payload:", FaceKeys.Payload(id));
        Assert.Equal(6, FaceKeys.Sessions(id, 6).Max);
        Assert.Equal(TimeSpan.FromHours(24), FaceKeys.Device("abc", 6).Window);
        Assert.Equal(TimeSpan.FromHours(1), FaceKeys.Ip("1.2.3.4", 30).Window);
    }
}
