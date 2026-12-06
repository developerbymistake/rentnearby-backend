using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social.Chat;

// B1, B3, B4: what leaves after a committed chat send. No database: the unread source and the hub are fakes, the context is
// design-only and never queried.
public class SocialAfterCommitFlushTests
{
    private static readonly Guid Room = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Me = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly Guid A = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000003");
    private static readonly DateTime At = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    private sealed class FakeUnread(Func<ChatUnreadDto>? fail = null) : ISocialUnreadSource
    {
        public int Calls { get; private set; }
        public CancellationToken Seen { get; private set; }

        public Task<IReadOnlyDictionary<Guid, ChatUnreadDto>> CountsAsync(IReadOnlyCollection<Guid> users, CancellationToken ct = default)
        {
            Calls++;
            Seen = ct;
            if (fail is not null) throw new InvalidOperationException("db down");
            return Task.FromResult<IReadOnlyDictionary<Guid, ChatUnreadDto>>(users.ToDictionary(u => u, _ => new ChatUnreadDto { Trips = 2, Total = 2 }));
        }
    }

    private sealed class FlakyRealtime : ISocialRealtime
    {
        public bool Fail { get; set; } = true;
        public List<List<SocialHubEvent>> Batches { get; } = [];

        public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events)
        {
            if (Fail) throw new InvalidOperationException("queue refused");
            Batches.Add(events.ToList());
            return Task.CompletedTask;
        }
    }

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);

    private static SocialAfterCommit Make(ApplicationDbContext db, ISocialRealtime rt, ISocialUnreadSource unread)
        => new(db, rt, new RecordingLiveHints(), new NoticeWriter(db), unread);

    private static SocialHubEvent Msg(Guid to) => new(to, SocialHubEventNames.DmMessage, new { roomId = Room });

    private static ChatMessageDto Message() => new() { Seq = 41, SenderId = Me, Text = "hi", CreatedAt = At, ExpiresAt = At.AddHours(24) };

    private static List<SocialChatService.FanRow> Members(string kind, params Guid[] users)
        => users.Select(u => new SocialChatService.FanRow { UserId = u, Kind = kind, Status = "A", Push = u != Me, TripKind = "plan" }).ToList();

    [Fact]
    public async Task A_cancelled_token_after_the_commit_still_enqueues_the_message()
    {
        using var db = Db();
        var rt = new RecordingSocialRealtime();
        var unread = new FakeUnread();
        var ac = Make(db, rt, unread);
        ac.Add(Msg(A));
        ac.UnreadFor([A]);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await ac.FlushAsync(cts.Token);

        Assert.Contains(rt.Sent, e => e.UserId == A && e.Event == SocialHubEventNames.DmMessage);
        Assert.Contains(rt.Sent, e => e.UserId == A && e.Event == SocialHubEventNames.DmUnread);
        Assert.False(unread.Seen.CanBeCanceled);
    }

    [Fact]
    public async Task A_throwing_unread_source_never_hides_the_message()
    {
        using var db = Db();
        var rt = new RecordingSocialRealtime();
        var ac = Make(db, rt, new FakeUnread(() => new ChatUnreadDto()));
        ac.Add(Msg(A));
        ac.UnreadFor([A]);

        await ac.FlushAsync();

        Assert.Single(rt.Sent);
        Assert.Equal(SocialHubEventNames.DmMessage, rt.Sent[0].Event);
    }

    [Fact]
    public async Task The_message_is_handed_to_the_queue_before_the_unread_query()
    {
        using var db = Db();
        var rt = new FlakyRealtime { Fail = false };
        var ac = Make(db, rt, new FakeUnread());
        ac.Add(Msg(A));
        ac.UnreadFor([A]);

        await ac.FlushAsync();

        Assert.Equal(2, rt.Batches.Count);
        Assert.Equal(SocialHubEventNames.DmMessage, rt.Batches[0].Single().Event);
        Assert.Equal(SocialHubEventNames.DmUnread, rt.Batches[1].Single().Event);
    }

    [Fact]
    public async Task Events_stay_queued_when_the_enqueue_throws_and_go_out_on_the_next_flush()
    {
        using var db = Db();
        var rt = new FlakyRealtime();
        var ac = Make(db, rt, new FakeUnread());
        ac.Add(Msg(A));

        await ac.FlushAsync();
        Assert.Empty(rt.Batches);

        rt.Fail = false;
        await ac.FlushAsync();
        Assert.Equal(A, rt.Batches.Single().Single().UserId);

        await ac.FlushAsync();
        Assert.Single(rt.Batches);
    }

    [Fact]
    public async Task A_replay_republishes_exactly_one_message_event_per_live_member_with_the_same_push_keys()
    {
        using var db = Db();
        var rt = new RecordingSocialRealtime();
        var rows = Members(ChatKinds.Direct, Me, A);
        var first = SocialChatService.PlanFanOut(rows, Me, Room, Message(), "Aman", withEvents: true);
        var again = SocialChatService.PlanFanOut(rows, Me, Room, Message(), "Aman", withEvents: true);
        var ac = Make(db, rt, new FakeUnread());
        ac.AddRange(again.Events);

        await ac.FlushAsync();

        Assert.Equal(2, rt.Sent.Count(e => e.Event == SocialHubEventNames.DmMessage));
        Assert.Single(rt.Sent, e => e.UserId == A && e.Event == SocialHubEventNames.DmMessage);
        Assert.Equal(first.Pushes.Select(p => p.Key), again.Pushes.Select(p => p.Key));
        Assert.Single(again.Pushes);
    }

    [Fact]
    public void A_direct_first_send_adds_pushes_only_because_its_events_were_queued_in_the_transaction()
    {
        var plan = SocialChatService.PlanFanOut(Members(ChatKinds.Direct, Me, A), Me, Room, Message(), "Aman", withEvents: false);
        Assert.Empty(plan.Events);
        Assert.Empty(plan.UnreadUsers);
        Assert.Single(plan.Pushes);
    }

    [Fact]
    public async Task A_trip_send_emits_unread_to_every_receiver_and_not_to_the_sender()
    {
        using var db = Db();
        var rt = new RecordingSocialRealtime();
        var plan = SocialChatService.PlanFanOut(Members(ChatKinds.Trip, Me, A, B), Me, Room, Message(), "Aman", withEvents: true);
        Assert.True(plan.IsTrip);
        var ac = Make(db, rt, new FakeUnread());
        ac.AddRange(plan.Events);
        ac.RoomUnreadFor(Room, 41, plan.UnreadUsers);

        await ac.FlushAsync();

        var unread = rt.Sent.Where(e => e.Event == SocialHubEventNames.DmUnread).Select(e => e.UserId).Order().ToArray();
        Assert.Equal(new[] { A, B }.Order().ToArray(), unread);
        Assert.DoesNotContain(Me, unread);
        Assert.Contains(rt.Sent, e => e.UserId == Me && e.Event == SocialHubEventNames.DmMessage);
        Assert.Equal(2, plan.Pushes.Count);
        var json = System.Text.Json.JsonSerializer.Serialize(rt.Sent.First(e => e.Event == SocialHubEventNames.DmUnread).Payload);
        Assert.Contains("\"lastSeq\":41", json);
        Assert.Contains(Room.ToString(), json);
    }

    [Fact]
    public void A_muted_member_gets_the_event_but_no_push_and_a_big_room_is_capped()
    {
        var rows = Members(ChatKinds.Trip, Me, A, B);
        rows[2].Push = false;
        var plan = SocialChatService.PlanFanOut(rows, Me, Room, Message(), "Aman", withEvents: true);
        Assert.Equal(3, plan.Events.Count);
        Assert.Single(plan.Pushes);

        var many = Members(ChatKinds.Trip, Enumerable.Range(0, 150).Select(_ => Guid.NewGuid()).Prepend(Me).ToArray());
        Assert.Equal(SocialChatService.UnreadEventCap, SocialChatService.PlanFanOut(many, Me, Room, Message(), "Aman", true).UnreadUsers.Count);
    }
}
