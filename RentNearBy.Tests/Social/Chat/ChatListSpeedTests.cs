using System.Reflection;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

// The chat list speed fixes, pinned from the SQL text and the cache (no database).
[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class ChatListSpeedTests
{
    [Theory]
    [InlineData(ChatBuckets.People)]
    [InlineData(ChatBuckets.Trips)]
    public void Unread_filter_runs_the_cheap_head_check_before_the_correlated_count(string bucket)
    {
        var sql = SocialChatService.RoomsSql(bucket, after: false, unread: true);
        var cheap = sql.IndexOf(SocialUnreadSql.TripMayHaveUnread("mm", "r"), StringComparison.Ordinal);
        var where = sql.IndexOf("WHERE mm.\"UserId\" = @me", StringComparison.Ordinal);
        var count = sql.IndexOf("SELECT count(*) FROM (", where, StringComparison.Ordinal);
        Assert.True(cheap > where, "cheap check missing from the WHERE");
        Assert.True(cheap < count, "cheap check must come before the per-room count");
        Assert.Contains("r.\"Kind\" <> 'T' OR", sql[where..]);
    }

    [Fact]
    public void Cheap_head_check_uses_the_same_floor_as_the_count_and_the_aliases_it_is_given()
    {
        var cheap = SocialUnreadSql.TripMayHaveUnread("mm", "rr");
        Assert.Contains("rr.\"LastSeq\" > GREATEST(mm.\"LastReadSeq\", mm.\"JoinedSeq\", mm.\"ClearedUpToSeq\", rr.\"FirstLiveSeq\" - 1)", cheap);
        Assert.Contains("GREATEST(mm.\"LastReadSeq\", mm.\"JoinedSeq\", mm.\"ClearedUpToSeq\", rr.\"FirstLiveSeq\" - 1)", SocialUnreadSql.Of("mm", "rr"));
        Assert.DoesNotContain("mu.", cheap);
    }

    [Fact]
    public void Unread_totals_count_only_trip_rooms_whose_head_is_past_the_read_floor()
    {
        var f = typeof(SocialChatService).GetField("UnreadSql", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) as string;
        Assert.Contains(SocialUnreadSql.TripMayHaveUnread("mu", "r"), f);
        Assert.Contains("mu.\"UnreadCount\" > 0 OR", f);
    }

    [Fact]
    public void Page_total_comes_from_the_burst_cache_and_every_writer_invalidates_it()
    {
        string Src(string p) => File.ReadAllText(Path.Combine(Root(), p));
        Assert.Contains("ChatUnreadCache.GetAsync(me,", Src("RentNearBy.Infrastructure/Services/Social/SocialChatService.Messages.cs"));
        Assert.Contains("ChatUnreadCache.Invalidate(all)", Src("RentNearBy.Infrastructure/Services/Social/SocialAfterCommit.cs"));
        Assert.Contains("ChatUnreadCache.Invalidate(me)", Src("RentNearBy.Infrastructure/Services/Social/SocialChatService.Read.cs"));
        var block = Src("RentNearBy.Infrastructure/Services/Buddy/Be1/UserBlockService.cs");
        Assert.Equal(2, block.Split("ChatUnreadCache.Invalidate(blockerId, blockedId)").Length - 1);
    }

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "RentNearBy.sln"))) d = d.Parent;
        return d!.FullName;
    }

    [Fact]
    public async Task Cache_computes_once_per_burst_and_joins_concurrent_misses()
    {
        ChatUnreadCache.Reset();
        var me = Guid.NewGuid();
        var calls = 0;
        var gate = new TaskCompletionSource();
        async Task<ChatUnreadDto> Load(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            await gate.Task;
            return new ChatUnreadDto { Trips = 3, Total = 3 };
        }
        var burst = Enumerable.Range(0, 3).Select(_ => ChatUnreadCache.GetAsync(me, Load)).ToArray();
        gate.SetResult();
        var all = await Task.WhenAll(burst);
        Assert.All(all, u => Assert.Equal(3, u.Trips));
        Assert.Equal(1, calls);
        Assert.Equal(3, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Invalidate_forces_a_fresh_count_and_a_stale_in_flight_result_is_not_stored()
    {
        ChatUnreadCache.Reset();
        var me = Guid.NewGuid();
        var value = 5;
        var calls = 0;
        Task<ChatUnreadDto> Load(CancellationToken _)
        {
            calls++;
            return Task.FromResult(new ChatUnreadDto { Trips = value });
        }
        Assert.Equal(5, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
        value = 0;
        Assert.Equal(5, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
        ChatUnreadCache.Invalidate(me);
        Assert.Equal(0, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
        Assert.Equal(2, calls);

        var gate = new TaskCompletionSource();
        async Task<ChatUnreadDto> Slow(CancellationToken _)
        {
            await gate.Task;
            return new ChatUnreadDto { Trips = 9 };
        }
        ChatUnreadCache.Invalidate(me);
        var pending = ChatUnreadCache.GetAsync(me, Slow);
        ChatUnreadCache.Invalidate(me);
        gate.SetResult();
        await pending;
        value = 1;
        Assert.Equal(1, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
    }

    [Fact]
    public async Task InvalidateAll_drops_every_entry_and_a_load_that_began_before_it_and_is_announced_as_Guid_Empty()
    {
        ChatUnreadCache.Reset();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var value = 1;
        Task<ChatUnreadDto> Load(CancellationToken _) => Task.FromResult(new ChatUnreadDto { Trips = value });
        var signal = new FakeSignal();
        ChatUnreadCache.Signal = signal;
        try
        {
            await ChatUnreadCache.GetAsync(a, Load);
            await ChatUnreadCache.GetAsync(b, Load);
            value = 2;
            Assert.Equal(1, (await ChatUnreadCache.GetAsync(a, Load)).Trips);
            ChatUnreadCache.InvalidateAll();
            Assert.Equal([Guid.Empty], signal.Sent);
            Assert.Equal(2, (await ChatUnreadCache.GetAsync(a, Load)).Trips);
            Assert.Equal(2, (await ChatUnreadCache.GetAsync(b, Load)).Trips);

            var gate = new TaskCompletionSource();
            async Task<ChatUnreadDto> Slow(CancellationToken _)
            {
                await gate.Task;
                return new ChatUnreadDto { Trips = 9 };
            }
            ChatUnreadCache.Invalidate(a);
            var pending = ChatUnreadCache.GetAsync(a, Slow);
            ChatUnreadCache.InvalidateLocal([Guid.Empty]);
            gate.SetResult();
            await pending;
            value = 3;
            Assert.Equal(3, (await ChatUnreadCache.GetAsync(a, Load)).Trips);
        }
        finally
        {
            ChatUnreadCache.Signal = null;
            ChatUnreadCache.Reset();
        }
    }

    private sealed class FakeSignal : IUnreadInvalidationSignal
    {
        private readonly List<Guid> _sent = [];
        public List<Guid> Sent { get { lock (_sent) return _sent.ToList(); } }
        public void Clear() { lock (_sent) _sent.Clear(); }
        public void Publish(IReadOnlyCollection<Guid> users) { lock (_sent) _sent.AddRange(users); }
    }

    [Fact]
    public async Task An_invalidation_is_announced_to_other_instances_and_a_remote_one_drops_the_entry_without_re_announcing()
    {
        ChatUnreadCache.Reset();
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        var value = 1;
        Task<ChatUnreadDto> Load(CancellationToken _) => Task.FromResult(new ChatUnreadDto { Trips = value });
        var signal = new FakeSignal();
        ChatUnreadCache.Signal = signal;
        try
        {
            Assert.Equal(1, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
            value = 2;
            ChatUnreadCache.Invalidate(me, other);
            Assert.Equal([me, other], signal.Sent);
            Assert.Equal(2, (await ChatUnreadCache.GetAsync(me, Load)).Trips);

            value = 3;
            signal.Clear();
            ChatUnreadCache.InvalidateLocal([me]);
            Assert.Empty(signal.Sent);
            Assert.Equal(3, (await ChatUnreadCache.GetAsync(me, Load)).Trips);
        }
        finally
        {
            ChatUnreadCache.Signal = null;
        }
    }

    [Fact]
    public void The_unread_signal_message_round_trips_and_the_own_echo_is_ignored()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.True(UnreadSignalMessage.TryDecode(UnreadSignalMessage.Encode("o1", [a, b]), out var origin, out var users));
        Assert.Equal("o1", origin);
        Assert.Equal([a, b], users);
        Assert.False(UnreadSignalMessage.TryDecode("junk", out _, out _));

        var signal = new RedisUnreadInvalidationSignal("localhost:1", "t", Microsoft.Extensions.Logging.Abstractions.NullLogger<RedisUnreadInvalidationSignal>.Instance);
        ChatUnreadCache.Reset();
        var calls = 0;
        Task<ChatUnreadDto> Load(CancellationToken _) { calls++; return Task.FromResult(new ChatUnreadDto()); }
        ChatUnreadCache.GetAsync(a, Load).GetAwaiter().GetResult();
        signal.OnMessage(UnreadSignalMessage.Encode(signal.Origin, [a]));
        ChatUnreadCache.GetAsync(a, Load).GetAwaiter().GetResult();
        Assert.Equal(1, calls);
        signal.OnMessage(UnreadSignalMessage.Encode("other", [a]));
        ChatUnreadCache.GetAsync(a, Load).GetAwaiter().GetResult();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cache_size_stays_bounded_and_invalidated_entries_are_reclaimed()
    {
        ChatUnreadCache.Reset();
        var max = ChatUnreadCache.MaxEntriesForTests;
        var users = Enumerable.Range(0, max + 20).Select(_ => Guid.NewGuid()).ToArray();
        Task<ChatUnreadDto> Load(CancellationToken _) => Task.FromResult(new ChatUnreadDto { Trips = 1 });
        foreach (var u in users) Assert.Equal(1, (await ChatUnreadCache.GetAsync(u, Load)).Trips);
        Assert.Equal(max, ChatUnreadCache.Count);
        ChatUnreadCache.Invalidate(users.Take(100));
        await Task.Delay(1100);
        var extra = Guid.NewGuid();
        Assert.Equal(1, (await ChatUnreadCache.GetAsync(extra, Load)).Trips);
        Assert.True(ChatUnreadCache.Count <= max - 99);
        Assert.Equal(1, (await ChatUnreadCache.GetAsync(extra, Load)).Trips);
    }

    [Fact]
    public void Account_deletion_invalidates_the_unread_of_the_peers_of_deleted_direct_rooms()
    {
        Assert.Contains("RETURNING \"PairHighId\" AS \"Value\"", SocialDeletionParticipant.RoomsLowSql);
        Assert.Contains("RETURNING \"PairLowId\" AS \"Value\"", SocialDeletionParticipant.RoomsHighSql);
        Assert.Contains("ChatUnreadCache.Invalidate(_peers", File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure/Services/Social/SocialDeletionParticipant.cs")));
    }
}
