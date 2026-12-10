using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Face;

public sealed class FaceAdminOptions
{
    public const string Section = "Face:Admin";

    public int PageSize { get; set; } = 20;
    public int DoneWindowDays { get; set; } = 30;
    public float LowScoreBelow { get; set; } = 0.45f;
    public int ManyAccountsPerDevice { get; set; } = 3;
    public bool ReverifyOnUpheldReport { get; set; } = true;

    // Re-embed job after a model swap (worker role only).
    public bool ReembedEnabled { get; set; } = true;
    public int ReembedBatch { get; set; } = 20;
    public int ReembedPauseMilliseconds { get; set; } = 250;
    public int ReembedIdleSeconds { get; set; } = 600;
}

public static class FaceAdminRules
{
    public const string ChipNotSamePerson = "Not the same person";
    public const string ChipFake = "Fake or AI-made";
    public const string ChipPoorQuality = "Poor quality";
    public const string ChipOther = "Other";

    public static readonly IReadOnlyList<string> RejectChips = [ChipNotSamePerson, ChipFake, ChipPoorQuality, ChipOther];

    public const int NoteMax = 300;
    public const int UrlSeconds = 60;
    public const int PageSizeMax = 50;

    public const string StatusPending = "pending";
    public const string StatusDone = "done";

    public const string FlagDuplicate = "duplicate";
    public const string FlagMockLocation = "mockLocation";
    public const string FlagLowScore = "lowScore";
    public const string FlagManyAccounts = "manyAccounts";
    public const string FlagPhotoMismatch = "photoMismatch";
    public const string FlagFlatFace = "flatFace";
    public const string FlagLandmarkMismatch = "landmarkMismatch";

    public const string PhotoMatch = "match";
    public const string PhotoNoMatch = "noMatch";
    public const string PhotoNoFace = "noFace";
    public const string PhotoNotChecked = "notChecked";

    public const string ErrorModelChanged = "FaceModelChanged";
    public const string ErrorModelsUnavailable = "FaceModelsUnavailable";
    public const string ErrorStoreUnavailable = "FaceStoreUnavailable";
    public const string ErrorFramesGone = "FaceFramesGone";
    public const string ErrorAlreadyDecided = "FaceAlreadyDecided";
    public const string ErrorNotActionable = "FaceCheckNotActionable";
    public const string ErrorNotFlagged = "FaceNotFlagged";

    public static string? Chip(string? reason) => RejectChips.FirstOrDefault(c => string.Equals(c, reason?.Trim(), StringComparison.Ordinal));

    public static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    public static bool NoteTooLong(string? note) => Note(note) is { } n && n.Length > NoteMax;

    public static int PageOf(int requested, int configured) => Math.Clamp(requested > 0 ? requested : configured, 1, PageSizeMax);

    public static string? Status(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        null or "" or StatusPending => StatusPending,
        StatusDone => StatusDone,
        _ => null,
    };

    public static IReadOnlyList<string> Flags(bool duplicate, bool? mock, float? matchScore, int deviceAccounts, FaceAdminOptions o,
        bool photoMismatch = false, bool flatFace = false, bool landmarkMismatch = false)
    {
        var flags = new List<string>(7);
        if (duplicate) flags.Add(FlagDuplicate);
        if (mock == true) flags.Add(FlagMockLocation);
        if (matchScore is { } m && m < o.LowScoreBelow) flags.Add(FlagLowScore);
        if (deviceAccounts >= o.ManyAccountsPerDevice) flags.Add(FlagManyAccounts);
        if (photoMismatch) flags.Add(FlagPhotoMismatch);
        if (flatFace) flags.Add(FlagFlatFace);
        if (landmarkMismatch) flags.Add(FlagLandmarkMismatch);
        return flags;
    }

    public static string PhotoCheck(Guid photoId, IReadOnlyCollection<Guid> compared, IReadOnlyCollection<Guid> noFace, IReadOnlyCollection<Guid> noMatch)
        => !compared.Contains(photoId) ? PhotoNotChecked
            : noFace.Contains(photoId) ? PhotoNoFace
            : noMatch.Contains(photoId) ? PhotoNoMatch
            : PhotoMatch;

    public static bool IsReset(bool hasRecord, string faceStatus) => hasRecord && faceStatus != FaceStatuses.Verified;

    // An upheld person report = the admin resolved it (Reject is "not upheld"); only person reports count.
    public static bool ReportUpholds(string listingType) => listingType == ReportScopes.User;

    public static bool SameModelSet(string rowModelVersion, string manifestModelVersion) => string.Equals(rowModelVersion, manifestModelVersion, StringComparison.Ordinal);
}
