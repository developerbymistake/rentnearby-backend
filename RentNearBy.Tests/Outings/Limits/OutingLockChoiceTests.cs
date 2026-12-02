using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Outings.Limits;

// The lock rule as a pure choice (ARCHITECTURE 7, C9): newest stay open, women-only needs the key, locks are sticky,
// unlock is bounded by the limit and only for an entitled owner. Free 4 / 2, Plus 10 / 6.
public class OutingLockChoiceTests
{
    private const string P = OutingKinds.Plan;
    private const string E = OutingKinds.Event;
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static OutingLockRow Row(string kind, int minute, bool women = false, bool locked = false, Guid? id = null)
        => new(id ?? Guid.NewGuid(), kind, T0.AddMinutes(minute), women, locked);

    private static List<OutingLockRow> Rows(string kind, int count, int from = 1, bool women = false, bool locked = false)
        => Enumerable.Range(from, count).Select(i => Row(kind, i, women, locked)).ToList();

    private static OutingLockTargets Choose(List<OutingLockRow> rows, int plans, int events, bool key, bool entitled)
        => OutingLockChoice.Choose(rows.Where(r => !r.Locked).ToList(), rows.Where(r => r.Locked).ToList(), plans, events, key, entitled);

    // The reconcile's UPDATE, in memory.
    private static List<OutingLockRow> Apply(List<OutingLockRow> rows, OutingLockTargets t)
        => rows.Select(r => t.Lock.Contains(r.Id) ? r with { Locked = true } : t.Unlock.Contains(r.Id) ? r with { Locked = false } : r).ToList();

    private static int Open(List<OutingLockRow> rows, string kind) => rows.Count(r => r.Kind == kind && !r.Locked);

    private static int Locked(List<OutingLockRow> rows, string kind) => rows.Count(r => r.Kind == kind && r.Locked);

    [Theory]
    [InlineData(P, 4)]
    [InlineData(E, 2)]
    public void Under_or_at_the_limit_nothing_changes(string kind, int limit)
    {
        var t = Choose(Rows(kind, limit), 4, 2, key: false, entitled: false);
        Assert.False(t.Changed);
        Assert.Equal((0, 0), (t.LockedPlans, t.LockedEvents));
    }

    [Theory]
    [InlineData(P, 7, 4, 3)]
    [InlineData(E, 6, 2, 4)]
    public void Expiry_keeps_the_newest_open_and_locks_the_oldest(string kind, int count, int stay, int locked)
    {
        var rows = Rows(kind, count);
        var t = Choose(rows, 4, 2, key: false, entitled: false);
        Assert.Equal(locked, t.Lock.Count);
        Assert.Empty(t.Unlock);
        Assert.Equal(rows.OrderBy(r => r.CreatedAt).Take(locked).Select(r => r.Id).OrderBy(x => x), t.Lock.OrderBy(x => x));
        Assert.Equal(stay, Open(Apply(rows, t), kind));
        Assert.Equal(locked, kind == P ? t.LockedPlans : t.LockedEvents);
    }

    // Matrix row 42.
    [Fact]
    public void Same_created_time_is_broken_by_id_and_is_the_same_on_every_run()
    {
        var rows = Enumerable.Range(0, 6).Select(_ => Row(P, 5)).ToList();
        var first = Choose(rows, 4, 2, false, false);
        var shuffled = rows.AsEnumerable().Reverse().ToList();
        var second = Choose(shuffled, 4, 2, false, false);
        Assert.Equal(2, first.Lock.Count);
        Assert.Equal(first.Lock.OrderBy(x => x), second.Lock.OrderBy(x => x));
        Assert.Equal(rows.OrderBy(r => r.Id).Take(2).Select(r => r.Id), first.Lock.OrderBy(x => x));
    }

    // Matrix row 43.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_run_is_empty(bool entitled)
    {
        var rows = Rows(P, 12).Concat(Rows(E, 8)).Concat(Rows(P, 3, from: 40, women: true)).ToList();
        var limits = entitled ? (10, 6) : (4, 2);
        var after = Apply(rows, Choose(rows, limits.Item1, limits.Item2, entitled, entitled));
        Assert.False(Choose(after, limits.Item1, limits.Item2, entitled, entitled).Changed);
    }

    // Matrix row 44.
    [Fact]
    public void Women_only_without_the_key_locks_and_takes_no_open_place()
    {
        var rows = Rows(P, 3).Concat(Rows(P, 2, from: 10, women: true)).ToList();
        var t = Choose(rows, 4, 2, key: false, entitled: false);
        Assert.Equal(rows.Where(r => r.WomenOnly).Select(r => r.Id).OrderBy(x => x), t.Lock.OrderBy(x => x));
        Assert.Equal(3, Open(Apply(rows, t), P));
        Assert.Equal(2, t.LockedPlans);
    }

    [Fact]
    public void Women_only_with_the_key_is_ranked_like_any_other()
    {
        var rows = Rows(P, 3).Concat(Rows(P, 2, from: 10, women: true)).ToList();
        Assert.False(Choose(rows, 10, 6, key: true, entitled: true).Changed);
    }

    // Matrix row 45.
    [Fact]
    public void Kinds_are_independent()
    {
        var rows = Rows(P, 6).Concat(Rows(E, 1)).ToList();
        var t = Choose(rows, 4, 2, false, false);
        Assert.Equal(2, t.Lock.Count);
        Assert.Equal((2, 0), (t.LockedPlans, t.LockedEvents));
        Assert.All(t.Lock, id => Assert.Equal(P, rows.Single(r => r.Id == id).Kind));
    }

    // Rows 23-24 rewritten: deleting an open item frees a slot and never brings a locked one back.
    [Theory]
    [InlineData(P, 4, 3)]
    [InlineData(E, 2, 3)]
    public void Locks_are_sticky_without_entitlement(string kind, int open, int locked)
    {
        var rows = Rows(kind, locked, locked: true).Concat(Rows(kind, open, from: 20)).ToList();
        rows.Remove(rows.Last());
        var t = Choose(rows, 4, 2, false, false);
        Assert.False(t.Changed);
        Assert.Equal(open - 1, Open(rows, kind));
        Assert.Equal(locked, kind == P ? t.LockedPlans : t.LockedEvents);
    }

    [Theory]
    [InlineData(P, 7, 10)]
    [InlineData(E, 5, 6)]
    public void Resubscribe_unlocks_everything_when_it_fits(string kind, int count, int paid)
    {
        var rows = Rows(kind, count);
        rows = Apply(rows, Choose(rows, 4, 2, false, false));
        var back = Choose(rows, 10, 6, key: true, entitled: true);
        Assert.Empty(back.Lock);
        Assert.Equal(Locked(rows, kind), back.Unlock.Count);
        Assert.True(Open(Apply(rows, back), kind) <= paid);
        Assert.Equal((0, 0), (back.LockedPlans, back.LockedEvents));
    }

    // R-S14: (10 women-only, expire, create 4, resubscribe) -> 10 open, 4 locked.
    [Fact]
    public void Bounded_unlock_for_plans_keeps_open_at_the_paid_limit()
    {
        var rows = Rows(P, 10, women: true);
        rows = Apply(rows, Choose(rows, 4, 2, key: false, entitled: false));
        Assert.Equal(10, Locked(rows, P));
        rows.AddRange(Rows(P, 4, from: 100));
        Assert.False(Choose(rows, 4, 2, false, false).Changed);

        var back = Choose(rows, 10, 6, key: true, entitled: true);
        var after = Apply(rows, back);
        Assert.Equal(6, back.Unlock.Count);
        Assert.Equal((10, 4), (Open(after, P), Locked(after, P)));
        Assert.Equal(4, back.LockedPlans);
        // Newest locked first.
        var newestLocked = rows.Where(r => r.Locked).OrderByDescending(r => r.CreatedAt).Take(6).Select(r => r.Id);
        Assert.Equal(newestLocked.OrderBy(x => x), back.Unlock.OrderBy(x => x));
        Assert.False(Choose(after, 10, 6, true, true).Changed);
    }

    // R-S14: (6 events, expire, create 2, resubscribe) -> 6 open, 2 locked.
    [Fact]
    public void Bounded_unlock_for_events_keeps_open_at_the_paid_limit()
    {
        var rows = Rows(E, 6);
        rows = Apply(rows, Choose(rows, 4, 2, false, false));
        Assert.Equal((2, 4), (Open(rows, E), Locked(rows, E)));
        rows.RemoveAll(r => !r.Locked);
        rows.AddRange(Rows(E, 2, from: 100));
        rows.AddRange(Rows(E, 2, from: 200, locked: true));

        var back = Choose(rows, 10, 6, true, true);
        var after = Apply(rows, back);
        Assert.Equal(4, back.Unlock.Count);
        Assert.Equal((6, 2), (Open(after, E), Locked(after, E)));
        Assert.Equal(2, back.LockedEvents);
    }

    [Fact]
    public void Not_entitled_never_unlocks_even_under_the_limit()
    {
        var rows = Rows(P, 3, locked: true).Concat(Rows(P, 1, from: 50)).ToList();
        var t = Choose(rows, 10, 6, key: true, entitled: false);
        Assert.False(t.Changed);
        Assert.Equal(3, t.LockedPlans);
    }

    [Fact]
    public void Entitled_without_the_key_leaves_women_only_locked()
    {
        var rows = Rows(P, 2, locked: true, women: true).Concat(Rows(P, 1, from: 50, locked: true)).ToList();
        var t = Choose(rows, 10, 6, key: false, entitled: true);
        Assert.Single(t.Unlock);
        Assert.Equal(2, t.LockedPlans);
    }

    [Fact]
    public void Entitled_above_a_lowered_limit_locks_the_oldest_and_unlocks_nothing()
    {
        var rows = Rows(P, 10).Concat(Rows(P, 2, from: 0 - 5, locked: true)).ToList();
        var t = Choose(rows, 8, 6, true, true);
        Assert.Equal(2, t.Lock.Count);
        Assert.Empty(t.Unlock);
        Assert.Equal(4, t.LockedPlans);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A_zero_or_negative_limit_locks_everything(int limit)
    {
        var rows = Rows(E, 2);
        Assert.Equal(2, Choose(rows, 4, limit, false, false).Lock.Count);
    }

    // open <= limit after EVERY transition, through a random walk of the states.
    [Fact]
    public void Open_never_exceeds_the_limit_after_any_transition()
    {
        var random = new Random(20261202);
        var rows = new List<OutingLockRow>();
        var minute = 0;
        for (var step = 0; step < 400; step++)
        {
            var plus = random.Next(3) == 0;
            var (plans, events) = plus ? (10, 6) : (4, 2);
            // A create is refused at the limit (the guard), so a new row only appears under it.
            var kind = random.Next(2) == 0 ? P : E;
            var women = plus && random.Next(4) == 0;
            if (Open(rows, kind) < (kind == P ? plans : events)) rows.Add(Row(kind, ++minute, women));
            if (rows.Count > 0 && random.Next(5) == 0) rows.RemoveAt(random.Next(rows.Count));

            rows = Apply(rows, Choose(rows, plans, events, key: plus, entitled: plus));
            Assert.True(Open(rows, P) <= plans, $"step {step}: plans {Open(rows, P)} > {plans}");
            Assert.True(Open(rows, E) <= events, $"step {step}: events {Open(rows, E)} > {events}");
            Assert.DoesNotContain(rows, r => !plus && r.WomenOnly && !r.Locked);
            Assert.False(Choose(rows, plans, events, plus, plus).Changed);
        }
    }

    [Fact]
    public void Rows_passed_in_the_wrong_list_are_ignored()
    {
        var locked = Rows(P, 2, locked: true);
        var t = OutingLockChoice.Choose(locked, [], 4, 2, false, false);
        Assert.False(t.Changed);
    }
}
