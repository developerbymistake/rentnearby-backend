namespace RentNearBy.Core.Interfaces.Social;

// The group chat of an outing. Every method runs on the caller's scoped context inside the caller's transaction; hub events
// are queued on the scoped after-commit collector and sent when the caller flushes it after commit.
public interface ITripGroupChat
{
    // Create transaction of a plan or event: the room and the owner's member row. Returns the room id.
    Task<Guid> OnOutingCreatedAsync(Guid tripId, Guid ownerId, CancellationToken ct = default);

    // Accept, friend direct join, invite accept, link join: member row + "joined" system line. Returns the room id.
    Task<Guid> OnMemberJoinedAsync(Guid tripId, Guid userId, CancellationToken ct = default);

    // Leave, remove, block: the member row ends and the watch group is left after commit.
    Task OnMemberGoneAsync(Guid tripId, Guid userId, CancellationToken ct = default);

    // The same member-gone path for one person on many outings (his account deletion), set-based: the statement count does
    // not grow with the number of outings.
    Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default);

    // The same with the reason the leaver sees (ChatLockReasons: left | removed | closed). The default keeps an older implementer
    // (a test fake) on the plain leave path.
    Task OnMemberGoneAsync(Guid tripId, Guid userId, string reason, CancellationToken ct = default)
        => OnMemberGoneAsync(tripId, userId, ct);

    Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, string reason, CancellationToken ct = default)
        => OnMemberGoneFromAsync(userId, tripIds, ct);

    // Title, dates, place, seats or the completion of the plan changed: members get DmRoomRefresh and re-read the room.
    Task OnOutingChangedAsync(Guid tripId, CancellationToken ct = default);

    // Owner delete and account tombstone: the room is closed for everyone.
    Task OnOutingDeletedAsync(Guid tripId, CancellationToken ct = default);

    // The same for many outings in ONE statement (account deletion of their owner).
    Task OnOutingsDeletedAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default);

    // Admin hide (hidden = true) and unhide: the room turns read-only and back.
    Task OnOutingHiddenAsync(Guid tripId, bool hidden, CancellationToken ct = default);

    // The owner changed who can send; a system line plus DmRoomSettings to every live member.
    Task SendModeChangedAsync(Guid roomId, Guid ownerId, bool onlyOwner, CancellationToken ct = default);
}
