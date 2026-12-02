using System.Reflection;
using System.Runtime.CompilerServices;
using RentNearBy.Infrastructure.Services.Social;
using StackExchange.Redis;

namespace RentNearBy.Tests.Support.Social;

// A clock the tests set by hand.
public sealed class MovingClock(DateTime utc) : TimeProvider
{
    private DateTimeOffset _now = new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    public override DateTimeOffset GetUtcNow() => _now;

    public void Set(DateTime utc) => _now = new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}

// In-memory Redis of the day's free Direct text: the take script (modelled command by command), SREM and SCARD, with the
// key's EXPIREAT read against the given clock. The real script runs in the REDIS_TEST_URL parity tests.
public sealed class DirectTextRedis
{
    public Dictionary<string, (HashSet<string> Members, long ExpireAtUnix)> Sets { get; } = [];
    public List<string> Log { get; } = [];
    public Exception? Throw { get; set; }
    public IConnectionMultiplexer Connection { get; }
    internal IDatabase Database { get; }
    internal TimeProvider Clock { get; }

    public DirectTextRedis(TimeProvider? clock = null)
    {
        Clock = clock ?? TimeProvider.System;
        var db = DispatchProxy.Create<IDatabase, DirectTextRedisProxy>();
        ((DirectTextRedisProxy)(object)db).Owner = this;
        Database = db;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, DirectTextRedisProxy>();
        ((DirectTextRedisProxy)(object)mux).Owner = this;
        Connection = mux;
    }

    public void Down() => Throw = new RedisConnectionException(ConnectionFailureType.UnableToConnect, "direct text redis down");

    public void Up() => Throw = null;

    // The next n commands answer OOM (a miss that never opens the breaker); after them the store works again.
    public int OomNext { get; set; }

    public int Used(string key)
    {
        lock (this) return Live(key)?.Count ?? 0;
    }

    internal HashSet<string>? Live(string key)
    {
        if (!Sets.TryGetValue(key, out var hit)) return null;
        if (Clock.GetUtcNow().ToUnixTimeSeconds() < hit.ExpireAtUnix) return hit.Members;
        Sets.Remove(key);
        return null;
    }
}

public class DirectTextRedisProxy : DispatchProxy
{
    internal DirectTextRedis Owner = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (name == "GetDatabase") return Owner.Database;
        lock (Owner)
        {
            Owner.Log.Add(name);
            var error = Owner.Throw;
            if (error is null && Owner.OomNext > 0)
            {
                Owner.OomNext--;
                error = new RedisServerException("OOM command not allowed when used memory > 'maxmemory'.");
            }
            if (error is not null)
                return typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethodDefinition)
                    .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [error]);
            switch (name)
            {
                case "ScriptEvaluateAsync" when args![0] is string script:
                    if (script == DirectTextQuota.RestoreScript)
                        return Task.FromResult(Restore(((RedisKey[])args[1]!)[0].ToString(), (RedisValue[])args[2]!));
                    if (script != DirectTextQuota.TakeScript) throw new NotSupportedException("unknown script");
                    return Task.FromResult(Take(((RedisKey[])args[1]!)[0].ToString(), (RedisValue[])args[2]!));
                case "SetRemoveAsync" when args![0] is RedisKey key && args[1] is RedisValue member:
                    return Task.FromResult(Owner.Live(key.ToString())?.Remove(member.ToString()) ?? false);
                case "SetLengthAsync" when args![0] is RedisKey key:
                    return Task.FromResult((long)(Owner.Live(key.ToString())?.Count ?? 0));
            }
        }
        throw new NotSupportedException($"DirectTextRedis does not support {name}");
    }

    private RedisResult Restore(string key, RedisValue[] argv)
    {
        var members = Owner.Live(key) ?? [];
        foreach (var id in argv.Skip(1)) members.Add(id.ToString());
        Owner.Sets[key] = (members, (long)argv[0]);
        return RedisResult.Create((RedisValue)members.Count);
    }

    private RedisResult Take(string key, RedisValue[] argv)
    {
        var members = Owner.Live(key);
        var id = argv[0].ToString();
        if (members is not null && members.Contains(id)) return RedisResult.Create((RedisValue)2);
        if ((members?.Count ?? 0) >= (long)argv[1]) return RedisResult.Create((RedisValue)0);
        members ??= [];
        members.Add(id);
        Owner.Sets[key] = (members, (long)argv[2]);
        return RedisResult.Create((RedisValue)1);
    }
}

// A real Redis for the parity tests. Never point it at a shared instance: the tests write dmfree:* keys of random users.
public static class RedisTestServer
{
    public const string EnvVar = "REDIS_TEST_URL";

    public const string SkipReason = "Set " + EnvVar + " to run";

    private static readonly Lazy<IConnectionMultiplexer> Lazy = new(() => ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable(EnvVar)!));

    public static bool IsAvailable => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar));

    public static IConnectionMultiplexer Connection => Lazy.Value;
}

public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = RedisTestServer.SkipReason;
        SkipUnless = nameof(RedisTestServer.IsAvailable);
        SkipType = typeof(RedisTestServer);
    }
}
