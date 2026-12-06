using System.Reflection;
using StackExchange.Redis;

namespace RentNearBy.Tests.Outings.Edge;

// In-memory Redis for the edge walls: string get / delete and the Lua scripts of the session cache and the limiter
// (recognised by the commands they hold). Counts every command and can be switched to fail like a stopped Redis.
public sealed class EdgeRedis
{
    public Dictionary<string, (string Value, int TtlSeconds)> Strings { get; } = [];
    public Dictionary<string, HashSet<string>> Sets { get; } = [];
    public Dictionary<string, (long Count, int TtlSeconds)> Counters { get; } = [];
    public Dictionary<string, List<(long AtMs, string Member)>> Windows { get; } = [];
    public List<string> Log { get; } = [];
    public Exception? Throw { get; set; }
    public IConnectionMultiplexer Connection { get; }
    internal IDatabase Database { get; }

    public int Commands => Log.Count;

    public EdgeRedis()
    {
        var db = DispatchProxy.Create<IDatabase, EdgeRedisProxy>();
        ((EdgeRedisProxy)(object)db).Owner = this;
        Database = db;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, EdgeRedisProxy>();
        ((EdgeRedisProxy)(object)mux).Owner = this;
        Connection = mux;
    }

    public void Down() => Throw = new RedisConnectionException(ConnectionFailureType.UnableToConnect, "edge redis down");

    public void OutOfMemory() => Throw = new RedisServerException("OOM command not allowed when used memory > 'maxmemory'.");

    public void Up() => Throw = null;
}

public class EdgeRedisProxy : DispatchProxy
{
    internal EdgeRedis Owner = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (name == "GetDatabase") return Owner.Database;
        if (!name.EndsWith("Async", StringComparison.Ordinal)) throw new NotSupportedException($"EdgeRedis does not support {name}");

        lock (Owner)
        {
            Owner.Log.Add(name);
            if (Owner.Throw is { } error) return Faulted(method.ReturnType, error);

            switch (name)
            {
                case "StringGetAsync" when args![0] is RedisKey key:
                    return Task.FromResult(Owner.Strings.TryGetValue(key.ToString(), out var hit) ? (RedisValue)hit.Value : RedisValue.Null);

                case "StringGetAsync" when args![0] is RedisKey[] keys:
                    return Task.FromResult(keys.Select(k => Owner.Strings.TryGetValue(k.ToString(), out var found) ? (RedisValue)found.Value : RedisValue.Null).ToArray());

                case "KeyDeleteAsync" when args![0] is RedisKey key:
                    return Task.FromResult(Owner.Strings.Remove(key.ToString()));

                case "ScriptEvaluateAsync" when args![0] is string script:
                    return Task.FromResult(Run(script, (RedisKey[])args[1]!, (RedisValue[])args[2]!));
            }
        }
        throw new NotSupportedException($"EdgeRedis does not support {name}");
    }

    private RedisResult Run(string script, RedisKey[] keys, RedisValue[] argv)
    {
        if (script.Contains("'SADD'", StringComparison.Ordinal))
        {
            Owner.Strings[keys[0].ToString()] = (argv[0].ToString(), (int)argv[1]);
            if (!Owner.Sets.TryGetValue(keys[1].ToString(), out var set)) Owner.Sets[keys[1].ToString()] = set = [];
            set.Add(argv[2].ToString());
            return RedisResult.Create((RedisValue)1);
        }
        if (script.Contains("'SMEMBERS'", StringComparison.Ordinal))
        {
            var removed = 0;
            if (Owner.Sets.Remove(keys[0].ToString(), out var ids))
                foreach (var id in ids)
                    if (Owner.Strings.Remove(argv[0].ToString() + id)) removed++;
            return RedisResult.Create((RedisValue)removed);
        }
        if (script.Contains("'INCR'", StringComparison.Ordinal))
        {
            var key = keys[0].ToString();
            var ttl = (int)argv[0];
            var count = Owner.Counters.TryGetValue(key, out var seen) ? seen.Count + 1 : 1;
            Owner.Counters[key] = (count, seen.Count == 0 ? ttl : seen.TtlSeconds);
            return RedisResult.Create(new RedisValue[] { count, Owner.Counters[key].TtlSeconds });
        }
        if (script.Contains("'ZREMRANGEBYSCORE'", StringComparison.Ordinal))
        {
            var key = keys[0].ToString();
            long now = (long)argv[0], window = (long)argv[1], max = (long)argv[2], permits = (long)argv[3];
            var token = argv[4].ToString();
            if (!Owner.Windows.TryGetValue(key, out var log)) Owner.Windows[key] = log = [];
            log.RemoveAll(x => x.AtMs <= now - window);
            if (log.Count + permits <= max)
            {
                for (var i = 0; i < permits; i++) log.Add((now, token + ":" + i));
                return RedisResult.Create(new RedisValue[] { 1, max - log.Count, 0 });
            }
            return RedisResult.Create(new RedisValue[] { 0, 0, window });
        }
        if (script.Contains("'ZREM'", StringComparison.Ordinal))
        {
            var removed = Owner.Windows.TryGetValue(keys[0].ToString(), out var log)
                ? log.RemoveAll(x => x.Member.StartsWith(argv[0].ToString() + ":", StringComparison.Ordinal))
                : 0;
            return RedisResult.Create((RedisValue)removed);
        }
        throw new NotSupportedException("EdgeRedis does not know this script");
    }

    private static object Faulted(Type returnType, Exception error)
        => typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethodDefinition)
            .MakeGenericMethod(returnType.GetGenericArguments()[0]).Invoke(null, [error])!;
}

// A clock the tests move by hand.
public sealed class EdgeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
