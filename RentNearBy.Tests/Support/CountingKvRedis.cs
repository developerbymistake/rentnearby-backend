using System.Collections.Concurrent;
using System.Reflection;
using StackExchange.Redis;

namespace RentNearBy.Tests.Support;

// In-memory Redis that counts calls: string GET (one key and MGET), SET and INCR. IsConnected is true; Down makes every call throw.
public sealed class CountingKvRedis
{
    public ConcurrentDictionary<string, string> Store { get; } = new();
    public ConcurrentDictionary<string, int> Calls { get; } = new();
    public bool Down { get; set; }
    public IConnectionMultiplexer Connection { get; }
    internal IDatabase Database { get; }

    public CountingKvRedis()
    {
        var db = DispatchProxy.Create<IDatabase, CountingKvProxy>();
        ((CountingKvProxy)(object)db).Owner = this;
        Database = db;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, CountingKvProxy>();
        ((CountingKvProxy)(object)mux).Owner = this;
        Connection = mux;
    }

    public int Count(string call) => Calls.GetValueOrDefault(call);

    public long Gen(string key) => Store.TryGetValue(key, out var v) ? long.Parse(v) : 0;
}

public class CountingKvProxy : DispatchProxy
{
    internal CountingKvRedis Owner = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (name == "GetDatabase") return Owner.Database;
        if (name == "get_IsConnected") return !Owner.Down;
        if (Owner.Down) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "fake redis down");

        switch (name)
        {
            case "StringGetAsync" when args![0] is RedisKey key:
                Owner.Calls.AddOrUpdate("GET", 1, (_, n) => n + 1);
                return Task.FromResult(Owner.Store.TryGetValue(key.ToString(), out var hit) ? (RedisValue)hit : RedisValue.Null);
            case "StringGetAsync" when args![0] is RedisKey[] keys:
                Owner.Calls.AddOrUpdate("MGET", 1, (_, n) => n + 1);
                return Task.FromResult(keys.Select(k => Owner.Store.TryGetValue(k.ToString(), out var v) ? (RedisValue)v : RedisValue.Null).ToArray());
            case "StringSetAsync" when args![0] is RedisKey key:
                Owner.Calls.AddOrUpdate("SET", 1, (_, n) => n + 1);
                Owner.Store[key.ToString()] = ((RedisValue)args[1]!).ToString();
                return Task.FromResult(true);
            case "StringIncrementAsync" when args![0] is RedisKey key:
                Owner.Calls.AddOrUpdate("INCR", 1, (_, n) => n + 1);
                var next = Owner.Store.AddOrUpdate(key.ToString(), "1", (_, v) => (long.Parse(v) + 1).ToString());
                return Task.FromResult(long.Parse(next));
        }
        throw new NotSupportedException($"CountingKvRedis does not support {name}");
    }
}
