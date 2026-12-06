using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Outings.Edge;
using RentNearBy.Tests.Outings.Security;

namespace RentNearBy.Tests.Social.Chat;

// Audit fixes: seat change time, push dedupe on replay, direct counter after commit, DmRead permits.
[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class ChatAuditFixTests
{
    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    [Fact]
    public void Every_seat_statement_stamps_the_trip_change_time_the_sync_reads()
    {
        foreach (var sql in new[] { OutingSeats.TakeSql, OutingSeats.GiveBackSql, OutingSeats.GiveBackEachSql })
            Assert.Contains("\"UpdatedAt\" = now()", sql);
        Assert.Contains("t.\"UpdatedAt\"", SocialChatSync.ChangedAt);
    }

    [Fact]
    public void A_message_the_receiver_already_read_never_pushes()
        => Assert.Contains("m.\"LastReadSeq\" < @seq", Norm(SocialChatService.RoomFanSql));

    private sealed class ThrowingQuota : IDirectTextQuota
    {
        public int Calls;

        public Task<DirectTextSlot> TakeAsync(Guid userId, Guid clientMessageId, CancellationToken ct = default) { Calls++; throw new InvalidOperationException("redis"); }
        public Task ReleaseAsync(Guid userId, Guid clientMessageId, DateOnly day) { Calls++; throw new InvalidOperationException("redis"); }
        public Task<bool> SpentAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> SpentInDbAsync(Guid userId, Guid? exceptClientMessageId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RestoreAsync(Guid userId, CancellationToken ct = default) { Calls++; throw new InvalidOperationException("redis"); }
        public DateTime ResetsAtUtc() => DateTime.UtcNow;
    }

    [Fact]
    public async Task A_counter_store_failure_after_the_commit_never_fails_the_stored_message()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var quota = new ThrowingQuota();
        var svc = new SocialChatService(db, null!, null!, TimeProvider.System, NullLogger<SocialChatService>.Instance, null!, null!, quota);
        var me = Guid.NewGuid();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);

        await svc.SettleDirectAsync(me, Guid.NewGuid(), new DirectTextSlot(DirectTextTake.Taken, day), stored: false);
        await svc.SettleDirectAsync(me, Guid.NewGuid(), new DirectTextSlot(DirectTextTake.Held, day), stored: true);
        await svc.RestoreDirectAsync(me, new DirectTextSlot(DirectTextTake.Taken, day), BuddyResult<ChatMessageDto>.Fail(SocialErrorTypes.PlusRequired), CancellationToken.None);

        Assert.Equal(3, quota.Calls);
    }

    private sealed class SecondDeniesLimiter(string denyKey) : IRateLimitService
    {
        public List<string> Taken { get; } = [];
        public List<string> Released { get; } = [];

        public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            if (key == denyKey) return Task.FromResult(new RateLimitResult(false, 0, TimeSpan.FromSeconds(5)));
            Taken.Add(key);
            return Task.FromResult(new RateLimitResult(true, 1, null, "tok"));
        }

        public Task ReleaseAsync(string key, string token) { Released.Add(key); return Task.CompletedTask; }
    }

    private sealed class NoChat : ISocialChatService
    {
        public Task<BuddyResult<ChatMessageDto>> SendAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<BuddyResult<ChatUnreadDto>> ReadAsync(Guid me, Guid roomId, long seq, CancellationToken ct = default) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task A_denied_second_read_limit_gives_the_first_permit_back()
    {
        var me = Guid.Parse("55555555-5555-4555-8555-555555555555");
        var room = Guid.NewGuid();
        var limiter = new SecondDeniesLimiter(OutingRateLimits.DmReadUser(me).Key);
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(me)), new HubGroupLog());

        var answer = await hub.DmRead(room.ToString(), 3, new NoChat(), limiter);

        Assert.True(answer.Throttled);
        Assert.Equal([OutingRateLimits.DmReadRoom(me, room).Key], limiter.Taken);
        Assert.Equal(limiter.Taken, limiter.Released);
    }

    private static readonly Guid TestMe = Guid.Parse("66666666-6666-4666-8666-666666666666");

    private static ApplicationDbContext Unreachable() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Timeout=1;Command Timeout=1", o => o.UseNetTopologySuite()).Options);

    [Fact]
    public async Task A_throwing_preflight_gives_both_send_permits_back_and_rethrows()
    {
        var limiter = new SecondDeniesLimiter("none");
        var client = Guid.NewGuid();
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(TestMe)), new HubGroupLog());
        using var db = Unreachable();

        await Assert.ThrowsAnyAsync<Exception>(() => hub.DmSend(Guid.NewGuid().ToString(), client.ToString(), "hi", new NoChat(), limiter, db));

        Assert.Equal(2, limiter.Taken.Count);
        Assert.Equal(limiter.Taken.Order(), limiter.Released.Order());
    }

    private sealed class ThrowingReadChat : ISocialChatService
    {
        public Task<BuddyResult<ChatMessageDto>> SendAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<BuddyResult<ChatUnreadDto>> ReadAsync(Guid me, Guid roomId, long seq, CancellationToken ct = default) => throw new InvalidOperationException("db");
    }

    [Fact]
    public async Task A_read_that_throws_gives_both_read_permits_back_and_rethrows()
    {
        var limiter = new SecondDeniesLimiter("none");
        var room = Guid.NewGuid();
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(TestMe)), new HubGroupLog());

        await Assert.ThrowsAsync<InvalidOperationException>(() => hub.DmRead(room.ToString(), 3, new ThrowingReadChat(), limiter));

        Assert.Equal(new[] { OutingRateLimits.DmReadRoom(TestMe, room).Key, OutingRateLimits.DmReadUser(TestMe).Key }.Order(), limiter.Taken.Order());
        Assert.Equal(limiter.Taken.Order(), limiter.Released.Order());
    }

    [Fact]
    public void A_direct_push_after_a_read_gets_a_fresh_key_and_inside_the_floor_collapses()
    {
        var user = Guid.NewGuid();
        var room = Guid.NewGuid();
        var t = new DateTime(2026, 12, 6, 10, 0, 10, DateTimeKind.Utc);
        var first = SocialPushCopy.DirectMessage(user, room, "A", 4, t).Key;
        Assert.Equal(first, SocialPushCopy.DirectMessage(user, room, "A", 4, t.AddSeconds(20)).Key);
        Assert.NotEqual(first, SocialPushCopy.DirectMessage(user, room, "A", 6, t.AddSeconds(20)).Key);
    }

    private static SocialChatService.FanRow Row(Guid user, long read) => new() { UserId = user, Kind = ChatKinds.Direct, Status = "Active", ReadSeq = read, Push = true };

    [Fact]
    public void Direct_fan_out_passes_the_receiver_read_floor_into_the_push_key()
    {
        var me = Guid.NewGuid();
        var him = Guid.NewGuid();
        var room = Guid.NewGuid();
        var at = new DateTime(2026, 12, 6, 10, 0, 10, DateTimeKind.Utc);
        var msg = new ChatMessageDto { Seq = 9, CreatedAt = at };
        string Plan(long read) => SocialChatService.PlanFanOut([Row(him, read)], me, room, msg, "A", false).Pushes.Single().Key;

        Assert.Equal(Plan(3), Plan(3));
        Assert.NotEqual(Plan(3), Plan(8));
    }

    [Fact]
    public void Read_repeats_allow_a_few_per_window_but_stay_bounded()
    {
        Assert.InRange(SocialChatService.ReadRepeatMax, 3, 6);
        Assert.Equal(TimeSpan.FromSeconds(30), SocialChatService.ReadRepeatWindow);
    }
}
