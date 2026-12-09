using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Social;

// Contract 2: sliding-window keys of the social routes (used through BuddyHttp.ReadLimitAsync / ActionLimitAsync).
public static class SocialRateLimits
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    // Redis front door of new direct chats (abuse wall only): the plan cap is the durable SQL count of the rolling 24 h
    // (SeekerNewChatsPerDay), so this number stays above the highest plan value.
    public const int NewChatsFrontDoorPerDay = 20;

    public static BuddyRateLimit Read(Guid userId) => new($"social:read:{userId}", 120, Minute);
    public static BuddyRateLimit Write(Guid userId) => new($"social:write:{userId}", 60, Minute);
    public static BuddyRateLimit ProfileEdit(Guid userId) => new($"social:profile:{userId}", 10, Day);
    public static BuddyRateLimit Publish(Guid userId) => new($"social:publish:{userId}", 10, Hour);
    public static BuddyRateLimit ChatNew(Guid userId) => new($"social:chatnew:{userId}", NewChatsFrontDoorPerDay, Day);
    // PUT /social/chat/rooms/{id}/mute.
    public static BuddyRateLimit ChatMute(Guid userId) => new($"social:chatmute:{userId}", 30, Minute);
    // PUT /social/official-chat/read and /mute.
    public static BuddyRateLimit OfficialChatRead(Guid userId) => new($"social:ocread:{userId}", 60, Minute);
    public static BuddyRateLimit OfficialChatMute(Guid userId) => new($"social:ocmute:{userId}", 30, Minute);
    public static BuddyRateLimit ChatSend(Guid userId) => new($"social:chatsend:{userId}", 30, Minute);
    // PUT /social/me/area: app start / resume / district change; the write itself is skipped while nothing changed (6 h).
    public static BuddyRateLimit Area(Guid userId) => new($"social:area:{userId}", 30, Day);
    public static BuddyRateLimit Report(Guid userId) => RentNearBy.Core.Models.Friends.FriendRateLimitKeys.Report(userId);

    // A chat send that stored nothing gives its ChatSend permit back (REST and hub): every refusal except 401/403/404, plus the
    // guidelines refusal. PlusRequired (403) keeps costing (safety review 2): the honest app shows no composer to a Free member,
    // so only a stale or scripted client sends there, and with the permit given back nothing would throttle that loop (there
    // is no global limiter; each refused send still costs the plan read and the room read).
    public static bool ChatSendGivesBack(string errorType)
        => errorType is SocialErrorTypes.GuidelinesNotAccepted
           || SocialErrorTypes.StatusOf(errorType) is not (401 or 403 or 404);
}
