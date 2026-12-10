using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceApi;

namespace RentNearBy.Tests.FaceApi;

// BE-34: the session store contract on the in-process store, and the Redis store's fail-closed behaviour and script text.
public class FaceSessionStoreTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static FaceSessionRecord Session(Guid? user = null) => new(Guid.NewGuid(), user ?? Guid.NewGuid(), "nonce", ["blink", "turn_left"], null, DateTime.UtcNow);

    private static readonly TimeSpan Session5 = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan Nonce2 = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task OneActiveAttemptPerUser()
    {
        var store = new MemoryFaceSessionStore();
        var user = Guid.NewGuid();
        Assert.True(await store.TryStartAsync(Session(user), Session5, Nonce2));
        Assert.True(await store.TryStartAsync(Session(), Session5, Nonce2));
    }

    [Fact]
    public async Task ANewSessionReplacesAnAbandonedOne_ButNeverAnUploadInFlight()
    {
        var store = new MemoryFaceSessionStore();
        var user = Guid.NewGuid();
        var first = Session(user);
        var second = Session(user);
        Assert.True(await store.TryStartAsync(first, Session5, Nonce2));
        Assert.True(await store.TryStartAsync(second, Session5, Nonce2));
        Assert.False(await store.NonceAliveAsync(first.SessionId));
        Assert.True(await store.NonceAliveAsync(second.SessionId));
        Assert.True(await store.TryClaimAsync(second.SessionId, Nonce2));
        Assert.False(await store.TryStartAsync(Session(user), Session5, Nonce2));
        Assert.True(await store.NonceAliveAsync(second.SessionId));
        await store.ReleaseClaimAsync(second.SessionId);
        Assert.True(await store.TryStartAsync(Session(user), Session5, Nonce2));
    }

    [Fact]
    public async Task NonceIsSingleUse_EvenUnderRace()
    {
        var store = new MemoryFaceSessionStore();
        var s = Session();
        await store.TryStartAsync(s, Session5, Nonce2);
        Assert.True(await store.NonceAliveAsync(s.SessionId));
        var wins = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => store.ConsumeNonceAsync(s.SessionId))));
        Assert.Equal(1, wins.Count(w => w));
        Assert.False(await store.NonceAliveAsync(s.SessionId));
        Assert.False(await store.ConsumeNonceAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task ExpiryEndsTheNonceTheLockAndTheSession()
    {
        var clock = new Clock();
        var store = new MemoryFaceSessionStore(clock);
        var user = Guid.NewGuid();
        var s = Session(user);
        await store.TryStartAsync(s, Session5, Nonce2);
        clock.Now += TimeSpan.FromSeconds(121);
        Assert.False(await store.NonceAliveAsync(s.SessionId));
        Assert.NotNull(await store.GetSessionAsync(s.SessionId));
        Assert.True(await store.TryStartAsync(Session(user), Session5, Nonce2));
        clock.Now += TimeSpan.FromSeconds(200);
        Assert.Null(await store.GetSessionAsync(s.SessionId));
    }

    [Fact]
    public async Task ReleaseActive_OnlyForTheOwningSession()
    {
        var store = new MemoryFaceSessionStore();
        var user = Guid.NewGuid();
        var s = Session(user);
        await store.TryStartAsync(s, Session5, Nonce2);
        await store.TryClaimAsync(s.SessionId, Nonce2);
        await store.ReleaseActiveAsync(user, Guid.NewGuid());
        Assert.False(await store.TryStartAsync(Session(user), Session5, Nonce2));
        await store.ReleaseActiveAsync(user, s.SessionId);
        Assert.True(await store.TryStartAsync(Session(user), Session5, Nonce2));
    }

    [Fact]
    public async Task PayloadAndResult_RoundTrip()
    {
        var store = new MemoryFaceSessionStore();
        var check = Guid.NewGuid();
        await store.SetPayloadAsync(check, "{\"a\":1}", TimeSpan.FromMinutes(5));
        Assert.Equal("{\"a\":1}", await store.GetPayloadAsync(check));
        await store.DeletePayloadAsync(check);
        Assert.Null(await store.GetPayloadAsync(check));
        var user = Guid.NewGuid();
        await store.SetResultAsync(check, new FaceResult(user, FaceUserStates.Review, 1, null), TimeSpan.FromMinutes(10));
        Assert.Equal(FaceUserStates.Review, (await store.GetResultAsync(check))!.State);
        Assert.Null(await store.GetResultAsync(Guid.NewGuid()));
    }

    // Redis down (or none in a production host): the two POST paths fail closed, the poll is a miss.
    [Fact]
    public async Task RedisStore_WithoutRedis_FailsClosedAndReadsMiss()
    {
        var store = new RedisFaceSessionStore(new RedisGuarded());
        Assert.False(store.IsAvailable);
        await Assert.ThrowsAsync<FaceStoreUnavailableException>(() => store.TryStartAsync(Session(), Session5, Nonce2));
        await Assert.ThrowsAsync<FaceStoreUnavailableException>(() => store.GetSessionAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<FaceStoreUnavailableException>(() => store.ConsumeNonceAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<FaceStoreUnavailableException>(() => store.SetPayloadAsync(Guid.NewGuid(), "x", TimeSpan.FromMinutes(1)));
        Assert.Null(await store.GetResultAsync(Guid.NewGuid()));
    }

    [Fact]
    public void RedisScripts_AreAtomicAndOwnerChecked()
    {
        // Replaced only when the lock still holds the id that was read and no upload has claimed it.
        Assert.Contains("held ~= ARGV[5] or redis.call('EXISTS', KEYS[5]) == 1 then return 0", RedisFaceSessionStore.StartScript);
        Assert.Contains("redis.call('DEL', KEYS[4])", RedisFaceSessionStore.StartScript);
        Assert.Contains("'EX'", RedisFaceSessionStore.StartScript);
        Assert.Equal(3, RedisFaceSessionStore.StartScript.Split("redis.call('SET'").Length - 1);
        Assert.Contains("redis.call('GET', KEYS[1]) == ARGV[1]", RedisFaceSessionStore.ReleaseScript);
        Assert.Contains("redis.call('DEL', KEYS[1])", RedisFaceSessionStore.ReleaseScript);
    }
}
