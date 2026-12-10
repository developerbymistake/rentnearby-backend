using System.Diagnostics;
using System.Numerics;

namespace RentNearBy.Core.Models.Face;

// Exact in-memory scan (spec 12.10): one contiguous float array per model version and vector length, N x length multiply-adds per query, SIMD dot product.
// Vectors are stored unit length. A snapshot is immutable once published; Add makes a copy-on-write append so a reader never sees a half-written vector.
public sealed class FaceDuplicateIndex
{
    private sealed record Snapshot(Guid[] Users, float[] Data, int Count, int Dimensions);

    private readonly object _write = new();
    private volatile Dictionary<(string Model, int Dimensions), Snapshot> _sets = new();

    public int Count => _sets.Values.Sum(s => s.Count);

    public int Load(IEnumerable<(Guid UserId, string Model, float[] Vector)> rows, int maxVectors)
    {
        var users = new Dictionary<(string Model, int Dimensions), List<Guid>>();
        var data = new Dictionary<(string Model, int Dimensions), List<float>>();
        var total = 0;
        var skipped = 0;
        foreach (var (userId, model, vector) in rows)
        {
            if (vector.Length == 0) continue;
            if (total >= maxVectors)
            {
                skipped++;
                continue;
            }
            var key = (model, vector.Length);
            if (!users.TryGetValue(key, out var u)) users[key] = u = [];
            if (!data.TryGetValue(key, out var d)) data[key] = d = [];
            u.Add(userId);
            d.AddRange(FaceEmbeddings.Normalised(vector));
            total++;
        }
        var next = users.ToDictionary(k => k.Key, k => new Snapshot(k.Value.ToArray(), data[k.Key].ToArray(), k.Value.Count, k.Key.Dimensions));
        lock (_write) _sets = next;
        return skipped;
    }

    public void Add(Guid userId, string model, float[] vector)
    {
        var dimensions = vector.Length;
        if (dimensions == 0) return;
        lock (_write)
        {
            var sets = new Dictionary<(string Model, int Dimensions), Snapshot>(_sets);
            sets.TryGetValue((model, dimensions), out var old);
            var users = new Guid[(old?.Count ?? 0) + 1];
            var data = new float[users.Length * dimensions];
            if (old is not null)
            {
                Array.Copy(old.Users, users, old.Count);
                Array.Copy(old.Data, data, old.Count * dimensions);
            }
            users[^1] = userId;
            Array.Copy(FaceEmbeddings.Normalised(vector), 0, data, (users.Length - 1) * dimensions, dimensions);
            sets[(model, dimensions)] = new Snapshot(users, data, users.Length, dimensions);
            _sets = sets;
        }
    }

    public (Guid? User, bool Complete) Find(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, TimeSpan budget)
    {
        if (query.Length == 0) return (null, true);
        var q = FaceEmbeddings.Normalised(query);
        var clock = Stopwatch.StartNew();
        foreach (var key in modelKeys.Distinct())
        {
            if (!_sets.TryGetValue((key, q.Length), out var set)) continue;
            var (user, complete) = Scan(set, q, exceptUser, threshold, clock, budget);
            if (user is not null || !complete) return (user, complete);
        }
        return (null, true);
    }

    private static (Guid? User, bool Complete) Scan(Snapshot set, float[] q, Guid exceptUser, float threshold, Stopwatch clock, TimeSpan budget)
    {
        var width = Vector<float>.Count;
        for (var i = 0; i < set.Count; i++)
        {
            if ((i & 1023) == 1023 && clock.Elapsed > budget) return (null, false);
            if (set.Users[i] == exceptUser) continue;
            var offset = i * set.Dimensions;
            var acc = Vector<float>.Zero;
            var k = 0;
            for (; k <= set.Dimensions - width; k += width)
                acc += new Vector<float>(set.Data, offset + k) * new Vector<float>(q, k);
            var dot = Vector.Sum(acc);
            for (; k < set.Dimensions; k++) dot += set.Data[offset + k] * q[k];
            if (dot >= threshold) return (set.Users[i], true);
        }
        return (null, true);
    }
}
