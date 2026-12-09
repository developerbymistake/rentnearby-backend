using System.Diagnostics;
using System.Numerics;

namespace RentNearBy.Core.Models.Face;

// Exact in-memory scan (spec 12.10): one contiguous float array per model version, N x 128 multiply-adds per query, SIMD dot product.
// Vectors are stored unit length. A snapshot is immutable once published; Add makes a copy-on-write append so a reader never sees a half-written vector.
public sealed class FaceDuplicateIndex
{
    private sealed record Snapshot(string Model, Guid[] Users, float[] Data, int Count);

    private readonly object _write = new();
    private volatile Dictionary<string, Snapshot> _sets = new();

    public int Count => _sets.Values.Sum(s => s.Count);

    public int Load(IEnumerable<(Guid UserId, string Model, float[] Vector)> rows, int maxVectors)
    {
        var users = new Dictionary<string, List<Guid>>();
        var data = new Dictionary<string, List<float>>();
        var total = 0;
        var skipped = 0;
        foreach (var (userId, model, vector) in rows)
        {
            if (vector.Length != FaceEmbeddings.Dimensions) continue;
            if (total >= maxVectors)
            {
                skipped++;
                continue;
            }
            if (!users.TryGetValue(model, out var u)) users[model] = u = [];
            if (!data.TryGetValue(model, out var d)) data[model] = d = [];
            u.Add(userId);
            d.AddRange(FaceEmbeddings.Normalised(vector));
            total++;
        }
        var next = users.ToDictionary(k => k.Key, k => new Snapshot(k.Key, k.Value.ToArray(), data[k.Key].ToArray(), k.Value.Count));
        lock (_write) _sets = next;
        return skipped;
    }

    public void Add(Guid userId, string model, float[] vector)
    {
        if (vector.Length != FaceEmbeddings.Dimensions) return;
        lock (_write)
        {
            var sets = new Dictionary<string, Snapshot>(_sets);
            sets.TryGetValue(model, out var old);
            var users = new Guid[(old?.Count ?? 0) + 1];
            var data = new float[users.Length * FaceEmbeddings.Dimensions];
            if (old is not null)
            {
                Array.Copy(old.Users, users, old.Count);
                Array.Copy(old.Data, data, old.Count * FaceEmbeddings.Dimensions);
            }
            users[^1] = userId;
            Array.Copy(FaceEmbeddings.Normalised(vector), 0, data, (users.Length - 1) * FaceEmbeddings.Dimensions, FaceEmbeddings.Dimensions);
            sets[model] = new Snapshot(model, users, data, users.Length);
            _sets = sets;
        }
    }

    public (Guid? User, bool Complete) Find(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, TimeSpan budget)
    {
        if (query.Length != FaceEmbeddings.Dimensions) return (null, true);
        var q = FaceEmbeddings.Normalised(query);
        var clock = Stopwatch.StartNew();
        foreach (var key in modelKeys.Distinct())
        {
            if (!_sets.TryGetValue(key, out var set)) continue;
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
            var offset = i * FaceEmbeddings.Dimensions;
            var acc = Vector<float>.Zero;
            var k = 0;
            for (; k <= FaceEmbeddings.Dimensions - width; k += width)
                acc += new Vector<float>(set.Data, offset + k) * new Vector<float>(q, k);
            var dot = Vector.Sum(acc);
            for (; k < FaceEmbeddings.Dimensions; k++) dot += set.Data[offset + k] * q[k];
            if (dot >= threshold) return (set.Users[i], true);
        }
        return (null, true);
    }
}
