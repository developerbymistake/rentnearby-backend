namespace RentNearBy.Core.Models.Face;

// The ONLY state vocabulary a user gets about a check (N-52/N-53/N-55); the one extra detail is the closed FaceHints token below.
// Every stage-1 reject, every admin reject and every retake is NotPassed; a dead-lettered check is TryAgain (not a try).
public static class FaceUserStates
{
    public const string Checking = "Checking";
    public const string Review = "Review";
    public const string Verified = "Verified";
    public const string NotPassed = "NotPassed";
    public const string TryAgain = "TryAgain";

    public static readonly IReadOnlyList<string> All = [Checking, Review, Verified, NotPassed, TryAgain];

    public static string Of(string checkState) => checkState switch
    {
        FaceCheckStates.Queued or FaceCheckStates.Running => Checking,
        FaceCheckStates.AwaitingAdmin => Review,
        FaceCheckStates.Approved => Verified,
        FaceCheckStates.AutoRejected or FaceCheckStates.AdminRejected or FaceCheckStates.Retake => NotPassed,
        _ => TryAgain,
    };

    public static bool CountsAsTry(string checkState) => checkState is not (FaceCheckStates.Error or FaceCheckStates.Retake);
}

// The only reject detail a response may carry (owner-approved): one of five tokens, never the raw ReasonCode. Spoof, challenge and admin ends stay null.
public static class FaceHints
{
    public const string FaceNotClear = "FaceNotClear";
    public const string PictureNotClear = "PictureNotClear";
    public const string MoreThanOneFace = "MoreThanOneFace";
    public const string PhotosNoMatch = "PhotosNoMatch";
    public const string AppNotConfirmed = "AppNotConfirmed";

    public static readonly IReadOnlyList<string> All = [FaceNotClear, PictureNotClear, MoreThanOneFace, PhotosNoMatch, AppNotConfirmed];

    public static string? Of(string checkState, string? reasonCode) => checkState != FaceCheckStates.AutoRejected ? null : reasonCode switch
    {
        FaceReasonCodes.NoFace or FaceReasonCodes.SmallFace => FaceNotClear,
        FaceReasonCodes.Dark or FaceReasonCodes.Blurry => PictureNotClear,
        FaceReasonCodes.MultiFace => MoreThanOneFace,
        FaceReasonCodes.NoMatch => PhotosNoMatch,
        FaceReasonCodes.DeviceUntrusted => AppNotConfirmed,
        _ => null,
    };
}

public static class FaceTries
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public static (int Left, DateTime? NextTryAt) Compute(IReadOnlyCollection<DateTime> times, int perDay, DateTime nowUtc)
    {
        var inWindow = times.Where(t => t > nowUtc - Window).OrderBy(t => t).ToList();
        var left = Math.Max(0, perDay - inWindow.Count);
        if (left > 0) return (left, null);
        var freeing = inWindow[inWindow.Count - perDay];
        return (0, freeing + Window);
    }
}
