using RentNearBy.Core.Models.Face;

namespace RentNearBy.Tests.FaceStages;

public class FaceDuplicateIndexTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static float[] Unit(int axis, float tilt = 0f)
    {
        var v = new float[FaceEmbeddings.Dimensions];
        v[axis] = 1f;
        v[(axis + 1) % v.Length] = tilt;
        return FaceEmbeddings.Normalised(v);
    }

    [Fact]
    public void A_vector_of_another_user_above_the_threshold_is_found_and_the_same_user_is_not()
    {
        var index = new FaceDuplicateIndex();
        var other = Guid.NewGuid();
        var me = Guid.NewGuid();
        index.Load([(other, "m1", Unit(3)), (me, "m1", Unit(7))], 100);
        Assert.Equal((other, true), index.Find(Unit(3), ["m1"], me, 0.5f, Budget));
        Assert.Equal((null, true), index.Find(Unit(7), ["m1"], me, 0.5f, Budget));
        Assert.Equal((null, true), index.Find(Unit(40), ["m1"], me, 0.5f, Budget));
    }

    [Fact]
    public void Only_vectors_of_the_asked_model_keys_are_compared()
    {
        var index = new FaceDuplicateIndex();
        var other = Guid.NewGuid();
        index.Load([(other, "old-model", Unit(3))], 100);
        Assert.Null(index.Find(Unit(3), ["new-model"], Guid.NewGuid(), 0.5f, Budget).User);
        Assert.Equal(other, index.Find(Unit(3), ["new-model", "old-model"], Guid.NewGuid(), 0.5f, Budget).User);
    }

    [Fact]
    public void The_threshold_separates_a_close_vector_from_a_far_one()
    {
        var index = new FaceDuplicateIndex();
        var other = Guid.NewGuid();
        index.Load([(other, "m", Unit(3, 0.5f))], 100);
        var cosine = FaceEmbeddings.Cosine(Unit(3, 0.5f), Unit(3));
        Assert.Equal(other, index.Find(Unit(3), ["m"], Guid.NewGuid(), cosine - 0.01f, Budget).User);
        Assert.Null(index.Find(Unit(3), ["m"], Guid.NewGuid(), cosine + 0.01f, Budget).User);
    }

    [Fact]
    public void Add_makes_a_pass_searchable_at_once_and_Load_replaces_everything()
    {
        var index = new FaceDuplicateIndex();
        var first = Guid.NewGuid();
        index.Add(first, "m", Unit(5));
        Assert.Equal(1, index.Count);
        Assert.Equal(first, index.Find(Unit(5), ["m"], Guid.NewGuid(), 0.9f, Budget).User);
        index.Load([], 10);
        Assert.Equal(0, index.Count);
    }

    [Fact]
    public void Load_counts_the_vectors_it_had_to_leave_out_and_skips_empty_ones()
    {
        var index = new FaceDuplicateIndex();
        var skipped = index.Load(Enumerable.Range(0, 5).Select(i => (Guid.NewGuid(), "m", Unit(i))).Append((Guid.NewGuid(), "m", Array.Empty<float>())), 3);
        Assert.Equal(2, skipped);
        Assert.Equal(3, index.Count);
    }

    [Fact]
    public void A_scan_that_runs_out_of_budget_says_incomplete_and_never_a_hit()
    {
        var index = new FaceDuplicateIndex();
        var rows = Enumerable.Range(0, 5000).Select(i => (Guid.NewGuid(), "m", Unit(i % 100)));
        index.Load(rows, 10_000);
        // Zero budget: stops at the first check (every 1024 vectors). The query matches nothing before that, so the answer is "incomplete".
        var result = index.Find(Unit(120), ["m"], Guid.NewGuid(), 0.99f, TimeSpan.Zero);
        Assert.Null(result.User);
        Assert.False(result.Complete);
    }

    [Fact]
    public void A_wrong_sized_query_finds_nothing()
        => Assert.Equal((null, true), new FaceDuplicateIndex().Find(new float[5], ["m"], Guid.NewGuid(), 0.1f, Budget));
}
