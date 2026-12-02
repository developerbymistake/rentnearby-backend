namespace RentNearBy.Core.Models.Social;

// A refusal: the error type and its data ({count}).
public sealed record PostLockRefusal(string ErrorType, object Data);

// Owner order 2026-11-28 (I-3): an outing with joined members cannot be deleted until they are removed or have left.
// otherMembers = Trips.MemberCount (the owner has no member row). Admin hide and account deletion never use this path.
public static class PostLockRules
{
    // Owner delete: RemoveMembersFirst {count} while other travellers are joined. null = allowed.
    public static PostLockRefusal? DeleteRefusal(int otherMembers)
        => otherMembers > 0 ? new PostLockRefusal(SocialErrorTypes.RemoveMembersFirst, new { count = otherMembers }) : null;
}
