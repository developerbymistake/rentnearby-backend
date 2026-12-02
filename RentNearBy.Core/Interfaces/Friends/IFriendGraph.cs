using RentNearBy.Core.DTOs.Friends;

namespace RentNearBy.Core.Interfaces.Friends;

// The friend graph as other services ask it. Raw SQL of other lanes uses FriendSql.AreFriends instead of this call.
public interface IFriendGraph
{
    // ONE primary-key probe on Friendships. False for the same id.
    Task<bool> AreFriendsAsync(Guid a, Guid b, CancellationToken ct = default);
}

// The pair state of the caller with many people in ONE statement (member rows, request rows, search rows). Never per row.
public interface IFriendRelationReader
{
    // Every asked id is in the answer; an unknown or blocked person reads FriendStates.None.
    Task<IReadOnlyDictionary<Guid, FriendStateDto>> ForManyAsync(Guid me, IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);
}
