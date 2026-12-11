namespace RentNearBy.Core.Models.Face;

// Words, route and dedupe key of the five photo-check notices (BE-26). One generic text for every reject in push and inbox (N-52: never which check failed or how
// it works; the on-screen result alone may carry a FaceHints token); no promise or time statement (N-55). The admin-decision lane (B3) uses Verified, Rejected and Retake from here.
public static class FaceNoticeCopy
{
    public const string Title = "Photo check";
    public const string NotPassedBody = "We could not verify you. Please try again.";
    public const string UnderReviewBody = "Thanks! Our team is reviewing your photos.";
    public const string VerifiedBody = "Our team approved your photo check. A blue tick now shows next to your name.";
    public const string AdminTitle = "Photo checks waiting";

    public static string Key(Guid checkId, string type) => $"face:{checkId:N}:{type}";

    public static InboxPushSpec NotPassed(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceNotPassed, NotPassedBody);

    public static InboxPushSpec UnderReview(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceUnderReview, UnderReviewBody);

    public static InboxPushSpec Verified(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceVerified, VerifiedBody);

    public static InboxPushSpec Rejected(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceRejected, NotPassedBody);

    public static InboxPushSpec Retake(Guid userId, Guid checkId) => Spec(userId, checkId, NotificationTypes.FaceRetake, NotPassedBody);

    public static string AdminBody(int waiting) => waiting == 1 ? "1 photo check is waiting for review." : $"{waiting} photo checks are waiting for review.";

    private static InboxPushSpec Spec(Guid userId, Guid checkId, string type, string body)
        => new(userId, type, Key(checkId, type), Title, body, UserNotificationRoutes.FaceVerify, InboxPushArgs.Empty);
}
