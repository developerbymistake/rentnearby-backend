using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceApi;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.FaceApi;

public class FaceServiceTests
{
    private sealed class FakeChecks : IFaceCheckStore
    {
        public FaceUserFacts? Facts { get; set; } = new(FaceStatuses.None, null, 3);
        public List<DateTime> Tries { get; set; } = [];
        public List<(Guid User, string Key, FaceCheckRow Row)> Rows { get; } = [];
        public List<FaceQueuedInsert> Inserts { get; } = [];
        public bool InsertResult { get; set; } = true;
        public int Queued { get; set; }

        public Task<FaceUserFacts?> GetFactsAsync(Guid userId) => Task.FromResult(Facts);

        public Task<IReadOnlyList<DateTime>> TryTimesAsync(Guid userId) => Task.FromResult<IReadOnlyList<DateTime>>(Tries);

        public Task<FaceCheckRow?> FindByKeyAsync(Guid userId, string key)
            => Task.FromResult(Rows.Where(r => r.User == userId && r.Key == key).Select(r => r.Row).FirstOrDefault());

        public Task<FaceCheckRow?> GetAsync(Guid userId, Guid checkId)
            => Task.FromResult(Rows.Where(r => r.User == userId && r.Row.Id == checkId).Select(r => r.Row).FirstOrDefault());

        public Task<FaceCheckRow?> LastAsync(Guid userId)
            => Task.FromResult(Rows.Where(r => r.User == userId).Select(r => r.Row).OrderByDescending(r => r.CreatedAt).FirstOrDefault());

        public Task<bool> InsertQueuedAsync(FaceQueuedInsert insert)
        {
            Inserts.Add(insert);
            if (!InsertResult) return Task.FromResult(false);
            Rows.Add((insert.UserId, insert.Key, new FaceCheckRow(insert.Id, FaceCheckStates.Queued, DateTime.UtcNow)));
            return Task.FromResult(true);
        }

        public Task<int> QueuedCountAsync(int cap) => Task.FromResult(Queued);
    }

    private sealed class FakeFlags(bool verify = true) : IFaceFlags
    {
        public bool Verify { get; set; } = verify;
        public Task<bool> VerifyEnabledAsync() => Task.FromResult(Verify);
        public Task<bool> GateEnabledAsync() => Task.FromResult(false);
        public void Invalidate() { }
    }

    private sealed class FakeQueue : IFaceQueueDepth
    {
        public int Depth { get; set; }
        public Task<int> DepthAsync(int cap) => Task.FromResult(Depth);
    }

    private sealed class Discards : IFaceFrameDiscard
    {
        public List<string> Paths { get; } = [];
        public Task DiscardAsync(IReadOnlyCollection<string> paths) { Paths.AddRange(paths); return Task.CompletedTask; }
    }

    private sealed class FailingStore(int failAt, RecordingFacePhotoStore inner) : IFacePhotoStore
    {
        private int _calls;

        public Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default)
            => ++_calls == failAt ? throw new FaceStoreException("down") : inner.SaveFrameAsync(userId, checkId, input, ct);

        public Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public string SignedUrl(Guid userId, string publicId) => throw new NotSupportedException();
        public Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> PingAsync() => Task.FromResult(true);
    }

    private sealed class CountingLimiter(IRateLimitService inner) : IRateLimitService
    {
        public int Taken { get; private set; }
        public int Released { get; private set; }

        public async Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            var result = await inner.CheckAsync(key, maxAttempts, window, permits);
            if (result.IsAllowed) Taken++;
            return result;
        }

        public Task ReleaseAsync(string key, string token)
        {
            Released++;
            return inner.ReleaseAsync(key, token);
        }
    }

    private sealed class Rig
    {
        public FaceOptions Options { get; } = new() { Enabled = true, TriesPerDay = 3, SessionsPerHour = 6, DevicePer24Hours = 6, IpPerHour = 30, BadRequestsPerHour = 10 };
        public FakeChecks Checks { get; } = new();
        public FakeFlags Flags { get; } = new();
        public FakeQueue Queue { get; } = new();
        public MemoryFaceSessionStore Sessions { get; } = new();
        public RecordingFacePhotoStore Photos { get; } = new();
        public Discards Discard { get; } = new();
        public CountingLimiter Limiter { get; } = new(new InMemoryRateLimitService());
        public IFacePhotoStore? Store { get; set; }
        public Guid Me { get; } = Guid.NewGuid();

        public FaceService Service() => new(Checks, Sessions, Flags, Queue, new Lazy<IFacePhotoStore>(() => Store ?? Photos), Discard, Limiter, Microsoft.Extensions.Options.Options.Create(Options), NullLogger<FaceService>.Instance);

        public async Task<FaceSessionDto> Start(string? device = "dev-1")
        {
            var r = await Service().StartSessionAsync(Me, device, "1.1.1.1");
            Assert.True(r.Ok, r.ErrorType);
            return r.Value!;
        }

        public FaceMetaRequest Meta(FaceSessionDto s, Action<FaceMetaRequest>? change = null)
        {
            var m = new FaceMetaRequest
            {
                Nonce = s.Nonce, DeviceId = "dev-1", IntegrityToken = "token", Lens = "front", Orientation = "portrait",
                StepTimingsMs = [800, 900], Location = new FaceLocationRequest { Lat = 30.3149, Lon = 78.0251, Accuracy = 25, Mock = false },
            };
            change?.Invoke(m);
            return m;
        }

        public FaceSubmission Submit(FaceSessionDto s, int attempt = 1, int frames = 3, Action<FaceMetaRequest>? change = null, byte[]? first = null)
            => new(Me, s.SessionId, attempt, Enumerable.Range(0, frames).Select(i => i == 0 && first is not null ? first : FaceRulesTests.Jpeg()).ToList(), Meta(s, change));
    }

    [Fact]
    public async Task Start_Success_IssuesNonceTwoDistinctStepsAndIntegrityNonce()
    {
        var rig = new Rig();
        var s = await rig.Start();
        Assert.Equal(2, s.Steps.Distinct().Count());
        Assert.Equal(3, s.TriesLeft);
        Assert.Equal(FaceRules.IntegrityNonce(s.Nonce, rig.Me, s.SessionId), s.IntegrityNonce);
        Assert.True(s.ExpiresAt > DateTime.UtcNow.AddSeconds(100));
        Assert.Empty(rig.Checks.Inserts);
    }

    [Fact]
    public async Task Start_Disabled_ByConfigOrByFlag()
    {
        var rig = new Rig();
        rig.Options.Enabled = false;
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        rig.Options.Enabled = true;
        rig.Flags.Verify = false;
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
    }

    [Fact]
    public async Task Start_QueueDeep_AnswersFaceBusyBeforeAnyPermitOrSession()
    {
        var rig = new Rig();
        rig.Queue.Depth = rig.Options.QueueMax;
        var r = await rig.Service().StartSessionAsync(rig.Me, "d", "ip");
        Assert.Equal(SocialErrorTypes.FaceBusy, r.ErrorType);
        Assert.Equal(rig.Options.BusyRetryAfterSeconds, RateLimitRetry.Of(r.ErrorData));
        Assert.Equal(0, rig.Limiter.Taken);
        rig.Queue.Depth = 0;
        Assert.True((await rig.Service().StartSessionAsync(rig.Me, "d", "ip")).Ok);
    }

    [Fact]
    public async Task Start_UserStateRefusals()
    {
        var rig = new Rig();
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.None, null, 1);
        Assert.Equal(SocialErrorTypes.PhotosRequired, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.Verified, DateTime.UtcNow, 3);
        Assert.Equal(SocialErrorTypes.FaceAlreadyVerified, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        foreach (var status in new[] { FaceStatuses.Checking, FaceStatuses.Review })
        {
            rig.Checks.Facts = new FaceUserFacts(status, null, 3);
            Assert.Equal(SocialErrorTypes.FaceAttemptActive, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        }
        rig.Checks.Facts = null;
        Assert.Equal(SocialErrorTypes.ProfileRequired, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.Rejected, null, 2);
        Assert.True((await rig.Service().StartSessionAsync(rig.Me, "d", "ip")).Ok);
        Assert.Equal(2, rig.Limiter.Taken);
    }

    [Fact]
    public async Task Start_TriesExhausted_NamesWhenTheNextTryOpens()
    {
        var rig = new Rig();
        var oldest = DateTime.UtcNow.AddHours(-20);
        rig.Checks.Tries = [DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-5), oldest];
        var r = await rig.Service().StartSessionAsync(rig.Me, null, "ip");
        Assert.Equal(SocialErrorTypes.FaceTriesExhausted, r.ErrorType);
        var seconds = RateLimitRetry.Of(r.ErrorData)!.Value;
        Assert.InRange(seconds, 3 * 3600 - 30, 4 * 3600 + 30);
        Assert.Equal(0, rig.Limiter.Taken);
    }

    [Fact]
    public async Task Start_SecondSessionWhileAnUploadIsInFlight_IsAttemptActive_AndGivesItsPermitsBack()
    {
        var rig = new Rig();
        var first = await rig.Start();
        Assert.True(await rig.Sessions.TryClaimAsync(first.SessionId, TimeSpan.FromSeconds(90)));
        var before = rig.Limiter.Taken;
        var r = await rig.Service().StartSessionAsync(rig.Me, "dev-1", "1.1.1.1");
        Assert.Equal(SocialErrorTypes.FaceAttemptActive, r.ErrorType);
        Assert.Equal(rig.Limiter.Taken - before, rig.Limiter.Released);
    }

    [Fact]
    public async Task Start_AfterAnAbandonedAttempt_ReplacesItAtOnce_AndTheOldOneIsExpired()
    {
        var rig = new Rig();
        var first = await rig.Start();
        var second = await rig.Start();
        Assert.NotEqual(first.SessionId, second.SessionId);
        var old = await rig.Service().SubmitAsync(rig.Submit(first));
        Assert.Equal(SocialErrorTypes.FaceSessionExpired, old.ErrorType);
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(second))).Ok);
    }

    [Fact]
    public async Task Nothing_is_accepted_while_the_check_cannot_really_run()
    {
        var rig = new Rig();
        var service = new FaceService(rig.Checks, rig.Sessions, rig.Flags, rig.Queue, new Lazy<IFacePhotoStore>(() => rig.Photos), rig.Discard, rig.Limiter,
            Microsoft.Extensions.Options.Options.Create(rig.Options), NullLogger<FaceService>.Instance, readiness: new NotReady());
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await service.StartSessionAsync(rig.Me, "d", "ip")).ErrorType);
        Assert.Equal(0, rig.Limiter.Taken);
    }

    private sealed class NotReady : IFaceReadiness
    {
        public string? Missing() => "integrity";
    }

    [Fact]
    public async Task Start_HourlyLimit_IsTooManyRequests()
    {
        var rig = new Rig();
        rig.Options.SessionsPerHour = 1;
        Assert.True((await rig.Service().StartSessionAsync(rig.Me, "d", "9.9.9.1")).Ok);
        await rig.Sessions.ReleaseActiveAsync(rig.Me, Guid.Empty);
        var r = await rig.Service().StartSessionAsync(rig.Me, "d", "9.9.9.1");
        Assert.Equal(SocialErrorTypes.TooManyRequests, r.ErrorType);
    }

    [Fact]
    public async Task Start_RedisDown_FailsClosedWithFaceBusy_AndGivesPermitsBack()
    {
        var rig = new Rig();
        var down = new FaceService(rig.Checks, new RedisFaceSessionStore(new RedisGuarded()), rig.Flags, rig.Queue, new Lazy<IFacePhotoStore>(() => rig.Photos), rig.Discard, rig.Limiter,
            Microsoft.Extensions.Options.Options.Create(rig.Options), NullLogger<FaceService>.Instance);
        var r = await down.StartSessionAsync(rig.Me, "d", "ip");
        Assert.Equal(SocialErrorTypes.FaceBusy, r.ErrorType);
        Assert.Equal(rig.Limiter.Taken, rig.Limiter.Released);
    }

    [Fact]
    public async Task Submit_Success_StoresFramesQueuesOneRowAndNeverHoldsTheToken()
    {
        var rig = new Rig();
        var s = await rig.Start();
        var r = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.True(r.Ok, r.ErrorType);
        var insert = Assert.Single(rig.Checks.Inserts);
        Assert.Equal(r.Value!.CheckId, insert.Id);
        Assert.Equal(FaceRules.KeyOf(s.SessionId, 1), insert.Key);
        Assert.Equal(string.Join(',', s.Steps), insert.Challenge);
        Assert.Equal(3, insert.FramePaths.Length);
        Assert.Equal(3, rig.Photos.Saved.Count);
        Assert.All(insert.FramePaths, p => Assert.StartsWith(FacePhotoPaths.FrameFolder(rig.Me, insert.Id), p));
        Assert.Equal((30.31f, 78.03f), (insert.Latitude, insert.Longitude));
        Assert.Equal(25, insert.AccuracyM);
        Assert.False(insert.Mock);
        Assert.Equal(FaceRules.DeviceHash("dev-1", rig.Options.DeviceSalt), insert.DeviceHash);
        Assert.Equal(3, insert.PhotoCount);
        Assert.True(insert.FramesExpireAt > DateTime.UtcNow.AddDays(6));
        // The token, timings and landmarks go to the Redis payload only.
        var payload = await rig.Sessions.GetPayloadAsync(insert.Id);
        Assert.Contains("\"integrityToken\":\"token\"", payload);
        Assert.DoesNotContain("token", string.Join('|', insert.Challenge, insert.DeviceHash, insert.Key));
        var res = await rig.Sessions.GetResultAsync(insert.Id);
        Assert.Equal((FaceUserStates.Checking, rig.Me), (res!.State, res.UserId));
        Assert.Empty(rig.Discard.Paths);
        Assert.False(await rig.Sessions.NonceAliveAsync(s.SessionId));
    }

    [Fact]
    public async Task Submit_SameKeyAgain_IsTheSameCheck_NoSecondUploadOrRow()
    {
        var rig = new Rig();
        var s = await rig.Start();
        var first = await rig.Service().SubmitAsync(rig.Submit(s));
        var again = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.True(again.Ok);
        Assert.Equal(first.Value!.CheckId, again.Value!.CheckId);
        Assert.Single(rig.Checks.Inserts);
        Assert.Equal(3, rig.Photos.Saved.Count);
    }

    [Fact]
    public async Task Submit_NewKeyOnAUsedSession_IsSessionExpired_AndStoresNothing()
    {
        var rig = new Rig();
        var s = await rig.Start();
        await rig.Service().SubmitAsync(rig.Submit(s));
        var saved = rig.Photos.Saved.Count;
        var r = await rig.Service().SubmitAsync(rig.Submit(s, attempt: 2));
        Assert.Equal(SocialErrorTypes.FaceSessionExpired, r.ErrorType);
        Assert.Equal(saved, rig.Photos.Saved.Count);
        Assert.Single(rig.Checks.Inserts);
    }

    [Fact]
    public async Task Precheck_SameKeyWhileTheFirstIsBetweenNonceAndInsert_IsRetryableBusy_NeverSessionExpired()
    {
        var rig = new Rig();
        var s = await rig.Start();
        Assert.True(await rig.Sessions.TryClaimAsync(s.SessionId, TimeSpan.FromSeconds(90)));
        Assert.True(await rig.Sessions.ConsumeNonceAsync(s.SessionId));
        var pre = await rig.Service().PrecheckAsync(rig.Me, s.SessionId, 1);
        Assert.Equal(SocialErrorTypes.FaceBusy, pre.Answer!.ErrorType);
    }

    [Fact]
    public async Task Submit_ProtocolErrors_CreateNoRowAndStoreNoPicture()
    {
        var rig = new Rig();
        rig.Options.BadRequestsPerHour = 100;
        var s = await rig.Start();
        var svc = rig.Service();
        async Task<string?> Run(FaceSubmission sub) => (await svc.SubmitAsync(sub)).ErrorType;

        Assert.Equal(SocialErrorTypes.FaceSessionExpired, await Run(rig.Submit(s, change: m => m.Nonce = "wrong")));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, frames: 2)));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, frames: 6)));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, first: [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4])));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, change: m => m.Lens = "back")));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, change: m => m.Lens = null)));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, change: m => m.DeviceId = null)));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, change: m => m.IntegrityToken = " ")));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(rig.Submit(s, change: m => m.Orientation = new string('x', 50))));
        Assert.Equal(SocialErrorTypes.FaceLocationMissing, await Run(rig.Submit(s, change: m => m.Location = null)));
        Assert.Equal(SocialErrorTypes.FaceLocationMissing, await Run(rig.Submit(s, change: m => m.Location!.Accuracy = 99999)));
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, await Run(new FaceSubmission(rig.Me, s.SessionId, 1, [FaceRulesTests.Jpeg(), FaceRulesTests.Jpeg(), FaceRulesTests.Jpeg()], null)));
        Assert.Empty(rig.Checks.Inserts);
        Assert.Empty(rig.Photos.Saved);
        // The session is still usable after protocol errors (nothing consumed).
        Assert.True(await rig.Sessions.NonceAliveAsync(s.SessionId));
        Assert.True((await svc.SubmitAsync(rig.Submit(s))).Ok);
    }

    [Fact]
    public async Task Submit_SomeoneElsesSession_IsSessionExpired()
    {
        var rig = new Rig();
        var s = await rig.Start();
        var other = new FaceSubmission(Guid.NewGuid(), s.SessionId, 1, rig.Submit(s).Frames, rig.Meta(s));
        var r = await rig.Service().SubmitAsync(other);
        Assert.Equal(SocialErrorTypes.FaceSessionExpired, r.ErrorType);
        Assert.Empty(rig.Photos.Saved);
    }

    [Fact]
    public async Task Submit_PastTheBadRequestLimit_Is429()
    {
        var rig = new Rig();
        rig.Options.BadRequestsPerHour = 2;
        var s = await rig.Start();
        var types = new List<string?>();
        for (var i = 0; i < 4; i++) types.Add((await rig.Service().SubmitAsync(rig.Submit(s, frames: 1))).ErrorType);
        Assert.Equal([SocialErrorTypes.FaceFramesInvalid, SocialErrorTypes.FaceFramesInvalid, SocialErrorTypes.TooManyRequests, SocialErrorTypes.TooManyRequests], types);
    }

    [Fact]
    public async Task Submit_QueueFilledWhileFilming_IsFaceBusy_AndConsumesNothing()
    {
        var rig = new Rig();
        var s = await rig.Start();
        rig.Queue.Depth = rig.Options.QueueMax;
        var r = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.Equal(SocialErrorTypes.FaceBusy, r.ErrorType);
        Assert.Empty(rig.Photos.Saved);
        Assert.True(await rig.Sessions.NonceAliveAsync(s.SessionId));
    }

    [Fact]
    public async Task Submit_UploadFailsHalfway_DiscardsWhatWasStored_KeepsTheSessionAndUsesNoTry()
    {
        var rig = new Rig();
        rig.Store = new FailingStore(failAt: 2, rig.Photos);
        var s = await rig.Start();
        var r = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.Equal(SocialErrorTypes.FaceBusy, r.ErrorType);
        Assert.Empty(rig.Checks.Inserts);
        Assert.Equal(rig.Photos.Saved.ToArray(), rig.Discard.Paths);
        Assert.Single(rig.Discard.Paths);
        Assert.True(await rig.Sessions.NonceAliveAsync(s.SessionId));
        Assert.Equal(1, rig.Limiter.Released);
    }

    [Fact]
    public async Task Submit_InsertRefused_DiscardsFramesAndPayload_AnswersFromTheUserState()
    {
        var rig = new Rig();
        var s = await rig.Start();
        rig.Checks.InsertResult = false;
        var r = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.Equal(SocialErrorTypes.FaceAttemptActive, r.ErrorType);
        Assert.Equal(3, rig.Discard.Paths.Count);
        var id = rig.Checks.Inserts.Single().Id;
        Assert.Null(await rig.Sessions.GetPayloadAsync(id));

        var rig2 = new Rig();
        var s2 = await rig2.Start();
        rig2.Checks.InsertResult = false;
        rig2.Checks.Facts = new FaceUserFacts(FaceStatuses.Verified, DateTime.UtcNow, 3);
        Assert.Equal(SocialErrorTypes.FaceAlreadyVerified, (await rig2.Service().SubmitAsync(rig2.Submit(s2))).ErrorType);
    }

    [Fact]
    public async Task Submit_TriesUsedUp_AndFlagOff()
    {
        var rig = new Rig();
        var s = await rig.Start();
        rig.Checks.Tries = [DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-3)];
        Assert.Equal(SocialErrorTypes.FaceTriesExhausted, (await rig.Service().SubmitAsync(rig.Submit(s))).ErrorType);
        rig.Checks.Tries = [];
        rig.Flags.Verify = false;
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await rig.Service().SubmitAsync(rig.Submit(s))).ErrorType);
    }

    [Fact]
    public async Task Submit_StagingBypass_AllowsAMissingToken_OnlyWhenSwitchedOn()
    {
        var rig = new Rig();
        var s = await rig.Start();
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, (await rig.Service().SubmitAsync(rig.Submit(s, change: m => m.IntegrityToken = null))).ErrorType);
        rig.Options.LoadTestBypassIntegrity = true;
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(s, change: m => m.IntegrityToken = null))).Ok);
    }

    private sealed class GatedStore(RecordingFacePhotoStore inner, TaskCompletionSource gate) : IFacePhotoStore
    {
        public int Calls;

        public async Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await gate.Task;
            return await inner.SaveFrameAsync(userId, checkId, input, ct);
        }

        public Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public string SignedUrl(Guid userId, string publicId) => throw new NotSupportedException();
        public Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> PingAsync() => Task.FromResult(true);
    }

    [Fact]
    public async Task Submit_ParallelSubmitsOnOneSession_UploadOnce_AndTwinsOfTheSameKeyGetTheSameCheck()
    {
        var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new GatedStore(rig.Photos, gate);
        rig.Store = store;
        var s = await rig.Start();
        var svc = rig.Service();
        var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() => svc.SubmitAsync(rig.Submit(s, attempt: i < 3 ? 1 : 2)))).ToList();
        await Task.Delay(100);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(3, Volatile.Read(ref store.Calls));
        Assert.Single(rig.Checks.Inserts);
        var winner = rig.Checks.Inserts.Single().Id;
        Assert.DoesNotContain(results, r => r.ErrorType == SocialErrorTypes.FaceSessionExpired && r.Ok);
        Assert.All(results.Take(3).Where(r => r.Ok), r => Assert.Equal(winner, r.Value!.CheckId));
    }

    private sealed class HangingStore : IFacePhotoStore
    {
        public Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default) => new TaskCompletionSource<string>().Task;
        public Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public string SignedUrl(Guid userId, string publicId) => throw new NotSupportedException();
        public Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string publicId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> PingAsync() => Task.FromResult(true);
    }

    [Fact]
    public async Task Submit_AHungStore_AnswersBusyWithinTheDeadline_AndReleasesTheDeviceBucket()
    {
        var rig = new Rig();
        rig.Options.FrameStoreSeconds = 1;
        rig.Store = new HangingStore();
        var s = await rig.Start();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await rig.Service().SubmitAsync(rig.Submit(s));
        Assert.Equal(SocialErrorTypes.FaceBusy, r.ErrorType);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        rig.Store = null;
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(s))).Ok);
    }

    [Fact]
    public async Task Status_AndKillSwitchRefusal_NeverBuildTheFaceStore()
    {
        var rig = new Rig();
        var svc = new FaceService(rig.Checks, rig.Sessions, rig.Flags, rig.Queue, new Lazy<IFacePhotoStore>(() => throw new InvalidOperationException("keys missing")),
            rig.Discard, rig.Limiter, Microsoft.Extensions.Options.Options.Create(new FaceOptions { Enabled = false }), NullLogger<FaceService>.Instance);
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await svc.StartSessionAsync(rig.Me, "dev-1", "1.1.1.1")).ErrorType);
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await svc.StatusAsync(rig.Me)).ErrorType);
    }

    [Fact]
    public async Task Submit_TheSameFrameBundleInAnotherSession_IsAReplay()
    {
        var rig = new Rig();
        var s = await rig.Start();
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(s))).Ok);
        var s2 = await rig.Start();
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, (await rig.Service().SubmitAsync(rig.Submit(s2))).ErrorType);
    }

    [Fact]
    public async Task Submit_FailureAfterTheNonceIsConsumed_FreesTheActiveLock()
    {
        var rig = new Rig();
        var s = await rig.Start();
        rig.Checks.InsertResult = false;
        await rig.Service().SubmitAsync(rig.Submit(s));
        rig.Checks.InsertResult = true;
        Assert.True((await rig.Service().StartSessionAsync(rig.Me, "dev-1", "1.1.1.1")).Ok);
    }

    [Fact]
    public async Task Submit_FailureBeforeTheNonce_ReleasesTheClaim_SoARetryWorks()
    {
        var rig = new Rig();
        rig.Store = new FailingStore(failAt: 1, rig.Photos);
        var s = await rig.Start();
        Assert.Equal(SocialErrorTypes.FaceBusy, (await rig.Service().SubmitAsync(rig.Submit(s))).ErrorType);
        rig.Store = null;
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(s))).Ok);
    }

    [Fact]
    public async Task Start_NeedsADeviceId_AndSubmitNeedsTheSameOne()
    {
        var rig = new Rig();
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, (await rig.Service().StartSessionAsync(rig.Me, null, "ip")).ErrorType);
        var s = await rig.Start("dev-1");
        Assert.Equal(SocialErrorTypes.FaceFramesInvalid, (await rig.Service().SubmitAsync(rig.Submit(s, change: m => m.DeviceId = "other"))).ErrorType);
    }

    [Fact]
    public async Task Submit_ChargesTheDeviceBucketOncePerAttempt()
    {
        var rig = new Rig();
        var s = await rig.Start();
        var before = rig.Limiter.Taken;
        Assert.True((await rig.Service().SubmitAsync(rig.Submit(s))).Ok);
        Assert.Equal(1, rig.Limiter.Taken - before);
        Assert.Equal(2, before);
    }

    [Fact]
    public async Task Precheck_AnswersCheapRefusalsBeforeAnyBodyIsRead()
    {
        var rig = new Rig();
        var s = await rig.Start();
        Assert.Null((await rig.Service().PrecheckAsync(rig.Me, s.SessionId, 1)).Answer);
        rig.Queue.Depth = rig.Options.QueueMax;
        Assert.Equal(SocialErrorTypes.FaceBusy, (await rig.Service().PrecheckAsync(rig.Me, s.SessionId, 1)).Answer!.ErrorType);
        rig.Queue.Depth = 0;
        rig.Flags.Verify = false;
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await rig.Service().PrecheckAsync(rig.Me, s.SessionId, 1)).Answer!.ErrorType);
        rig.Flags.Verify = true;
        Assert.Equal(SocialErrorTypes.FaceSessionExpired, (await rig.Service().PrecheckAsync(rig.Me, Guid.NewGuid(), 1)).Answer!.ErrorType);
    }

    [Fact]
    public async Task Check_ServedFromRedisFirst_NeverForAnotherUser()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        await rig.Sessions.SetResultAsync(id, new FaceResult(rig.Me, FaceUserStates.NotPassed, 2, null), TimeSpan.FromMinutes(1));
        var mine = await rig.Service().CheckAsync(rig.Me, id);
        Assert.Equal((FaceUserStates.NotPassed, 2), (mine!.State, mine.TriesLeft));
        Assert.Null(await rig.Service().CheckAsync(Guid.NewGuid(), id));
        Assert.Empty(rig.Checks.Inserts);
    }

    [Theory]
    [InlineData(FaceCheckStates.Queued, FaceUserStates.Checking)]
    [InlineData(FaceCheckStates.AwaitingAdmin, FaceUserStates.Review)]
    [InlineData(FaceCheckStates.Approved, FaceUserStates.Verified)]
    [InlineData(FaceCheckStates.AutoRejected, FaceUserStates.NotPassed)]
    [InlineData(FaceCheckStates.AdminRejected, FaceUserStates.NotPassed)]
    [InlineData(FaceCheckStates.Error, FaceUserStates.TryAgain)]
    public async Task Check_FallsBackToTheTable_WithTheUserVocabulary(string state, string expected)
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        rig.Checks.Rows.Add((rig.Me, "k", new FaceCheckRow(id, state, DateTime.UtcNow)));
        Assert.Equal(expected, (await rig.Service().CheckAsync(rig.Me, id))!.State);
        Assert.Null(await rig.Service().CheckAsync(rig.Me, Guid.NewGuid()));
    }

    [Fact]
    public async Task Check_FromRedis_CarriesTheCachedHint()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        await rig.Sessions.SetResultAsync(id, new FaceResult(rig.Me, FaceUserStates.NotPassed, 2, null, FaceHints.FaceNotClear), TimeSpan.FromMinutes(1));
        Assert.Equal(FaceHints.FaceNotClear, (await rig.Service().CheckAsync(rig.Me, id))!.Hint);
    }

    [Theory]
    [InlineData(FaceCheckStates.AutoRejected, FaceReasonCodes.Blurry, FaceHints.PictureNotClear)]
    [InlineData(FaceCheckStates.AutoRejected, FaceReasonCodes.SpoofSuspected, null)]
    [InlineData(FaceCheckStates.AdminRejected, FaceReasonCodes.Blurry, null)]
    [InlineData(FaceCheckStates.Error, FaceReasonCodes.FramesGone, null)]
    [InlineData(FaceCheckStates.Queued, null, null)]
    public async Task Check_AndStatus_FromTheTable_GiveTheSameHint(string state, string? reason, string? hint)
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.Rejected, null, 2);
        rig.Checks.Rows.Add((rig.Me, "k", new FaceCheckRow(id, state, DateTime.UtcNow, reason)));
        Assert.Equal(hint, (await rig.Service().CheckAsync(rig.Me, id))!.Hint);
        Assert.Equal(hint, (await rig.Service().StatusAsync(rig.Me)).Value!.LastResult!.Hint);
    }

    [Theory]
    [InlineData(FaceReasonCodes.NoMatch, FaceHints.PhotosNoMatch)]
    [InlineData(FaceReasonCodes.SpoofSuspected, null)]
    public async Task TheRealSettler_WritesTheHintTheCheckRouteServes(string reason, string? hint)
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        var services = new ServiceCollection().AddSingleton<IFaceCheckStore>(rig.Checks).BuildServiceProvider();
        var settler = new RentNearBy.Infrastructure.Services.FaceWorker.FaceCheckSettler(
            services.GetRequiredService<IServiceScopeFactory>(),
            rig.Sessions, [], Microsoft.Extensions.Options.Options.Create(new FaceOptions()), NullLogger<RentNearBy.Infrastructure.Services.FaceWorker.FaceCheckSettler>.Instance);
        await settler.SettleAsync(rig.Me, id, "k:1", FaceCheckStates.AutoRejected, reason);
        Assert.Equal(hint, (await rig.Service().CheckAsync(rig.Me, id))!.Hint);
    }

    [Fact]
    public async Task Check_StillAnswersWhileTheKillSwitchIsOff()
    {
        var rig = new Rig();
        rig.Flags.Verify = false;
        var id = Guid.NewGuid();
        rig.Checks.Rows.Add((rig.Me, "k", new FaceCheckRow(id, FaceCheckStates.AwaitingAdmin, DateTime.UtcNow)));
        Assert.Equal(FaceUserStates.Review, (await rig.Service().CheckAsync(rig.Me, id))!.State);
    }

    [Fact]
    public async Task Status_ShowsVerifiedDateOnlyWhenVerified()
    {
        var rig = new Rig();
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.Review, DateTime.UtcNow, 2);
        rig.Checks.Rows.Add((rig.Me, "k", new FaceCheckRow(Guid.NewGuid(), FaceCheckStates.AutoRejected, DateTime.UtcNow)));
        rig.Checks.Tries = [DateTime.UtcNow.AddHours(-1)];
        var s = (await rig.Service().StatusAsync(rig.Me)).Value!;
        Assert.Equal((FaceStatuses.Review, 2, 2, FaceUserStates.NotPassed), (s.Status, s.PhotoCount, s.TriesLeft, s.LastResult!.State));
        Assert.Null(s.VerifiedAt);
        rig.Checks.Facts = new FaceUserFacts(FaceStatuses.Verified, DateTime.UtcNow, 3);
        Assert.NotNull((await rig.Service().StatusAsync(rig.Me)).Value!.VerifiedAt);
        rig.Flags.Verify = false;
        Assert.Equal(SocialErrorTypes.FaceDisabled, (await rig.Service().StatusAsync(rig.Me)).ErrorType);
    }

    [Fact]
    public void NoDtoCarriesARawReasonScoreLocationDeviceOrPicture()
    {
        string[] forbidden = ["reason", "score", "lat", "lon", "device", "hash", "path", "url", "embedding", "token", "integrity"];
        foreach (var type in new[] { typeof(FaceStatusDto), typeof(FaceCheckStatusDto), typeof(FaceAcceptedDto), typeof(FaceLastResultDto) })
            foreach (var p in type.GetProperties())
                foreach (var word in forbidden)
                    Assert.DoesNotContain(word, p.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, FaceHints.All.Count);
        Assert.DoesNotContain(typeof(FaceSessionDto).GetProperties(), p => p.Name.Contains("Photo", StringComparison.OrdinalIgnoreCase));
    }
}
