using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// Spec 25: the guidelines gate, the message settings the server enforces, blocks and the chat security rules
// (plan rooms built on OutingSeed through OutingJoinKit). Needs RENTNEARBY_TEST_DB; skipped without it.
public class SocialSafetyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx, bool plus = false)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10, plus), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new RentNearBy.Infrastructure.Services.InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx));
    }

    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;

    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }

    private async Task<Guid> PersonAsync(bool guidelines = true, string policy = MessagePolicies.Everyone, bool notifyMessages = true)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, guidelines: guidelines, messagePolicy: policy, notifyMessages: notifyMessages);
        return id;
    }

    private async Task<int> OutboxAsync(string prefix)
    {
        await using var ctx = CreateContext();
        return await ctx.OutboxMessages.CountAsync(o => o.Key.StartsWith(prefix));
    }

    private static string N(Guid id) => id.ToString("N");

    // A plan with its room and `members` joined through the invite link (the real join path).
    private static async Task<(Guid Owner, Guid Room, List<Guid> Members)> PlanGroupAsync(OutingJoinKit kit, int members)
    {
        var ctx = kit.Ctx;
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax);
        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        var list = new List<Guid>();
        for (var i = 0; i < members; i++)
        {
            var m = await OutingJoinKit.SeekerAsync(ctx);
            var r = await kit.Links.RedeemAsync(m, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() });
            Assert.True(r.Ok, r.ErrorType);
            list.Add(m);
        }
        var room = await ctx.Set<ChatRoom>().Where(r => r.TripId == trip && r.Kind == ChatKinds.Trip).Select(r => r.Id).SingleAsync();
        return (owner, room, list);
    }

    // ------------------------------------------------------------------ guidelines

    [IntegrationFact]
    public async Task First_chat_message_is_refused_until_the_guidelines_are_accepted_and_nothing_is_stored()
    {
        var starter = await PersonAsync(guidelines: false);
        var other = await PersonAsync();
        await using (var ctx = CreateContext())
        {
            Assert.False((await Profiles(ctx).GetMeAsync(starter)).GuidelinesAccepted);
            var refused = await Chat(ctx).StartAsync(starter, other, Guid.NewGuid(), "Hi, going to Manali too?");
            Assert.Equal(SocialErrorTypes.GuidelinesNotAccepted, refused.ErrorType);
            Assert.Equal(403, SocialErrorTypes.StatusOf(refused.ErrorType!));
            var pre = await Chat(ctx).WithUserAsync(starter, other);
            Assert.True(pre.Ok, pre.ErrorType);
            Assert.Equal(0, pre.Value!.NewChats.Used);
        }
        await using (var check = CreateContext())
        {
            Assert.Equal(0, await check.Set<ChatRoom>().CountAsync(r => r.RequestedByUserId == starter));
            Assert.Equal(0, await check.Set<ChatMessage>().CountAsync(m => m.SenderId == starter));
        }
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(starter)).Ok);
            Assert.True((await Profiles(ctx).GetMeAsync(starter)).GuidelinesAccepted);
            Assert.True((await Chat(ctx).StartAsync(starter, other, Guid.NewGuid(), "Hi, going to Manali too?")).Ok);
        }
    }

    [IntegrationFact]
    public async Task Accepting_twice_keeps_the_first_time_and_a_new_version_asks_again()
    {
        var me = await PersonAsync(guidelines: false);
        var other = await PersonAsync();
        DateTime? first;
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(me)).Ok);
            first = (await ctx.Set<UserProfile>().AsNoTracking().SingleAsync(p => p.UserId == me)).GuidelinesAcceptedAt;
            Assert.NotNull(first);
        }
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(me)).Ok);
            var p = await ctx.Set<UserProfile>().AsNoTracking().SingleAsync(x => x.UserId == me);
            Assert.Equal(first, p.GuidelinesAcceptedAt);
            Assert.Equal(SocialLimits.GuidelinesVersion, p.GuidelinesVersion);
        }
        await using (var ctx = CreateContext())
        {
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "UserProfiles" SET "GuidelinesVersion" = 0 WHERE "UserId" = {me}""");
            Assert.False((await Profiles(ctx).GetMeAsync(me)).GuidelinesAccepted);
            Assert.Equal(SocialErrorTypes.GuidelinesNotAccepted, (await Chat(ctx).StartAsync(me, other, Guid.NewGuid(), "Hello")).ErrorType);
            Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(me)).Ok);
            Assert.True((await Profiles(ctx).GetMeAsync(me)).GuidelinesAccepted);
        }
    }

    [IntegrationFact]
    public async Task Accepting_without_a_profile_is_profile_required()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        Assert.Equal(SocialErrorTypes.ProfileRequired, (await Profiles(ctx).AcceptGuidelinesAsync(id)).ErrorType);
        Assert.False((await Profiles(ctx).GetMeAsync(id)).GuidelinesAccepted);
    }

    [IntegrationFact]
    public async Task A_receivers_first_reply_needs_the_guidelines_too()
    {
        var starter = await PersonAsync();
        var receiver = await PersonAsync(guidelines: false);
        Guid room;
        await using (var ctx = CreateContext())
        {
            var started = await Chat(ctx).StartAsync(starter, receiver, Guid.NewGuid(), "Hi, going to Manali too?");
            Assert.True(started.Ok, started.ErrorType);
            room = started.Value!.Room.RoomId;
            Assert.True((await Chat(ctx).MessagesAsync(receiver, room, null, null, null)).Ok);
            Assert.Equal(SocialErrorTypes.GuidelinesNotAccepted, (await Chat(ctx).SendAsync(receiver, room, Guid.NewGuid(), "Yes!")).ErrorType);
        }
        await using (var check = CreateContext())
        {
            Assert.Equal(ChatRoomStatuses.Request, (await check.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room)).Status);
            Assert.Equal(1, await check.Set<ChatMessage>().CountAsync(m => m.RoomId == room));
        }
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(receiver)).Ok);
            Assert.True((await Chat(ctx).SendAsync(receiver, room, Guid.NewGuid(), "Yes!")).Ok);
        }
    }

    // ------------------------------------------------------------------ plan group chat

    [IntegrationFact]
    public async Task Plan_chat_send_needs_the_guidelines_and_masks_contact_details()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (owner, room, members) = await PlanGroupAsync(kit, 1);
        var member = members[0];
        await ctx.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "UserProfiles" SET "GuidelinesAcceptedAt" = NULL, "GuidelinesVersion" = 0 WHERE "UserId" = {member}""");

        Assert.Equal(SocialErrorTypes.GuidelinesNotAccepted, (await kit.ChatService.SendAsync(member, room, Guid.NewGuid(), "Hello all")).ErrorType);
        Assert.True((await kit.ChatService.MessagesAsync(member, room, null, null, null)).Ok);
        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Welcome")).Ok);
        Assert.True((await Profiles(ctx).AcceptGuidelinesAsync(member)).Ok);
        var sent = await kit.ChatService.SendAsync(member, room, Guid.NewGuid(), "call me 9876543210");
        Assert.True(sent.Ok, sent.ErrorType);
        Assert.True(sent.Value!.Masked);
        Assert.DoesNotContain("9876543210", sent.Value.Text);
    }

    // P9: the Messages switch never silences a plan room; only the per-room mute does.
    [IntegrationFact]
    public async Task Plan_room_push_ignores_the_messages_switch_and_only_mute_silences()
    {
        await using var ctx = CreateContext();
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4, plus: true));
        var (owner, room, members) = await PlanGroupAsync(kit, 2);
        var (switchedOff, muted) = (members[0], members[1]);
        await ctx.Set<UserProfile>().Where(p => p.UserId == switchedOff).ExecuteUpdateAsync(s => s.SetProperty(p => p.NotifyMessages, false));
        Assert.True((await kit.ChatService.SetMuteAsync(muted, room, true)).Ok);

        Assert.True((await kit.ChatService.SendAsync(owner, room, Guid.NewGuid(), "Bus leaves at 7")).Ok);
        Assert.Equal(1, await OutboxAsync($"chat:{N(room)}:{N(switchedOff)}:"));
        Assert.Equal(0, await OutboxAsync($"chat:{N(room)}:{N(muted)}:"));
        Assert.Equal(0, await OutboxAsync($"chat:{N(room)}:{N(owner)}:"));
    }

    // ------------------------------------------------------------------ settings: who can message

    [IntegrationFact]
    public async Task Message_policy_friends_lets_only_friends_start_a_chat()
    {
        var target = await PersonAsync(policy: MessagePolicies.Friends);
        var stranger = await PersonAsync();
        var friend = await PersonAsync();
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, target, [friend]);

        Assert.False((await Chat(ctx).WithUserAsync(stranger, target)).Value!.CanMessage);
        Assert.Equal(SocialErrorTypes.CannotMessage, (await Chat(ctx).StartAsync(stranger, target, Guid.NewGuid(), "Hi")).ErrorType);
        Assert.Equal(0, await ctx.Set<ChatRoom>().CountAsync(r => r.RequestedByUserId == stranger));
        Assert.True((await Chat(ctx).WithUserAsync(friend, target)).Value!.CanMessage);
        var started = await Chat(ctx).StartAsync(friend, target, Guid.NewGuid(), "Hi");
        Assert.True(started.Ok, started.ErrorType);
        Assert.Equal(ChatRoomStatuses.Active, started.Value!.Room.Status);
    }

    [IntegrationFact]
    public async Task Message_policy_everyone_lets_anyone_start_a_chat()
    {
        var target = await PersonAsync();
        var stranger = await PersonAsync();
        await using var ctx = CreateContext();
        Assert.True((await Chat(ctx).StartAsync(stranger, target, Guid.NewGuid(), "Hi")).Ok);
    }

    // ------------------------------------------------------------------ settings: notifications

    [IntegrationFact]
    public async Task Direct_message_push_is_skipped_when_the_receiver_turned_messages_off()
    {
        var sender = await PersonAsync();
        var quiet = await PersonAsync(notifyMessages: false);
        var loud = await PersonAsync();
        Guid quietRoom, loudRoom;
        await using (var ctx = CreateContext())
        {
            quietRoom = (await Chat(ctx, plus: true).StartAsync(sender, quiet, Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
            loudRoom = (await Chat(ctx, plus: true).StartAsync(sender, loud, Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        }
        Assert.Equal(0, await OutboxAsync($"chat:{N(quietRoom)}:{N(quiet)}:"));
        Assert.Equal(1, await OutboxAsync($"chat:{N(loudRoom)}:{N(loud)}:"));
    }

    // ------------------------------------------------------------------ blocked people

    [IntegrationFact]
    public async Task A_blocked_person_cannot_start_a_chat_either_way_and_unblock_brings_it_back()
    {
        var p = await PeopleAsync(2);
        var blockId = Guid.NewGuid();
        await using (var ctx = CreateContext())
        {
            ctx.UserBlocks.Add(new UserBlock { Id = blockId, BlockerId = p[0], BlockedId = p[1], CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            Assert.Equal(SocialErrorTypes.PersonNotFound, (await Chat(ctx).StartAsync(p[1], p[0], Guid.NewGuid(), "Hi")).ErrorType);
            Assert.Equal(SocialErrorTypes.PersonNotFound, (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).ErrorType);
            Assert.Equal(SocialErrorTypes.PersonNotFound, (await Chat(ctx).WithUserAsync(p[1], p[0])).ErrorType);
        }
        await using (var ctx = CreateContext())
        {
            ctx.UserBlocks.Remove(await ctx.UserBlocks.SingleAsync(b => b.Id == blockId));
            await ctx.SaveChangesAsync();
            Assert.True((await Chat(ctx).StartAsync(p[1], p[0], Guid.NewGuid(), "Hi")).Ok);
        }
    }

    [IntegrationFact]
    public async Task A_send_into_a_blocked_room_is_acked_but_never_reaches_the_blocker()
    {
        var p = await PeopleAsync(2);
        Guid room;
        await using (var ctx = CreateContext())
        {
            room = (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?")).Value!.Room.RoomId;
            Assert.True((await Chat(ctx).SendAsync(p[1], room, Guid.NewGuid(), "Yes!")).Ok);
            Assert.True((await Chat(ctx).ReadAsync(p[0], room, 99)).Ok);
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = p[0], BlockedId = p[1], CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            await new SocialBlockParticipant(ctx).OnBlockedAsync(p[0], p[1]);
        }
        await using (var ctx = CreateContext())
            Assert.True((await Chat(ctx, plus: true).SendAsync(p[1], room, Guid.NewGuid(), "Are you there?")).Ok);
        await using var check = CreateContext();
        Assert.NotNull((await check.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room)).BlockedAt);
        Assert.Equal(0, (await check.Set<ChatRoomMember>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.UserId == p[0])).UnreadCount);
    }

    [IntegrationFact]
    public async Task Block_and_unblock_through_the_block_service_close_and_reopen_the_direct_room()
    {
        var p = await PeopleAsync(2);
        Guid room;
        await using (var ctx = CreateContext())
        {
            room = (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?")).Value!.Room.RoomId;
            Assert.True((await Chat(ctx).SendAsync(p[1], room, Guid.NewGuid(), "Yes!")).Ok);
            Assert.True((await Chat(ctx).ReadAsync(p[0], room, 99)).Ok);
        }
        await using (var ctx = CreateContext())
            Assert.Equal(RentNearBy.Core.Interfaces.Buddy.BlockResult.Done, (await BlockService(ctx).BlockAsync(p[0], p[1])).Result);
        await using (var ctx = CreateContext())
        {
            Assert.NotNull((await ctx.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room)).BlockedAt);
            Assert.Equal(1, await ctx.UserBlocks.CountAsync(b => b.BlockerId == p[0] && b.BlockedId == p[1]));
        }
        await using (var ctx = CreateContext())
            Assert.Equal(RentNearBy.Core.Interfaces.Buddy.BlockResult.Done, (await BlockService(ctx).UnblockAsync(p[0], p[1])).Result);
        await using (var ctx = CreateContext())
        {
            Assert.Null((await ctx.Set<ChatRoom>().AsNoTracking().SingleAsync(r => r.Id == room)).BlockedAt);
            Assert.Equal(0, await ctx.UserBlocks.CountAsync(b => b.BlockerId == p[0] && b.BlockedId == p[1]));
            Assert.True((await Chat(ctx, plus: true).SendAsync(p[1], room, Guid.NewGuid(), "Back again")).Ok);
        }
        await using var check = CreateContext();
        Assert.Equal(1, (await check.Set<ChatRoomMember>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.UserId == p[0])).UnreadCount);
    }

    // ------------------------------------------------------------------ chat security

    [IntegrationFact]
    public async Task Only_members_read_or_send_in_a_room_and_text_over_500_is_refused_with_nothing_stored()
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var room = (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?")).Value!.Room.RoomId;
        Assert.True((await Chat(ctx).SendAsync(p[1], room, Guid.NewGuid(), "Yes!")).Ok);

        Assert.Equal(SocialErrorTypes.RoomNotFound, (await Chat(ctx).MessagesAsync(p[2], room, null, null, null)).ErrorType);
        Assert.Equal(SocialErrorTypes.RoomNotFound, (await Chat(ctx, plus: true).SendAsync(p[2], room, Guid.NewGuid(), "let me in")).ErrorType);
        Assert.Equal(SocialErrorTypes.RoomNotFound, (await Chat(ctx).ReadAsync(p[2], room, 5)).ErrorType);
        Assert.Null(await Chat(ctx).RoomAsync(p[2], room));

        Assert.Equal(SocialErrorTypes.TextTooLong,
            (await Chat(ctx, plus: true).SendAsync(p[0], room, Guid.NewGuid(), new string('a', SocialLimits.ChatTextMax + 1))).ErrorType);
        Assert.Equal(2, await ctx.Set<ChatMessage>().CountAsync(m => m.RoomId == room));
        Assert.True((await Chat(ctx, plus: true).SendAsync(p[0], room, Guid.NewGuid(), new string('a', SocialLimits.ChatTextMax))).Ok);
        Assert.Equal(3, await ctx.Set<ChatMessage>().CountAsync(m => m.RoomId == room));
    }

    [IntegrationFact]
    public async Task Email_and_link_are_masked_in_the_stored_text()
    {
        var p = await PeopleAsync(2);
        await using var ctx = CreateContext();
        var room = (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "mail me abc@gmail.com or see https://example.org/x")).Value!.Room.RoomId;
        var stored = await ctx.Set<ChatMessage>().AsNoTracking().SingleAsync(m => m.RoomId == room && m.Seq == 1);
        Assert.True(stored.Masked);
        Assert.DoesNotContain("abc@gmail.com", stored.Body);
        Assert.DoesNotContain("example.org", stored.Body);
    }

    private static RentNearBy.Infrastructure.Services.Buddy.Be1.UserBlockService BlockService(ApplicationDbContext ctx)
        => new(ctx, [new SocialBlockParticipant(ctx)], new RentNearBy.Tests.Friends.FakeTripClosure(), new RecordingLiveHints(),
            NullLogger<RentNearBy.Infrastructure.Services.Buddy.Be1.UserBlockService>.Instance);
}
