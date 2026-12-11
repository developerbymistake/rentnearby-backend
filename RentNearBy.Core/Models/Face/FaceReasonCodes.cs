namespace RentNearBy.Core.Models.Face;

// FaceChecks.ReasonCode of a stage-1 end (varchar 20). Internal only: tuning and audit; a response never carries the raw code, only the five FaceHints tokens mapped by FaceHints.Of (N-52).
public static class FaceReasonCodes
{
    public const string NoFace = "NoFace";
    public const string MultiFace = "MultiFace";
    public const string Blurry = "Blurry";
    public const string Dark = "Dark";
    public const string SmallFace = "SmallFace";
    public const string ChallengeFailed = "ChallengeFailed";
    public const string SpoofSuspected = "SpoofSuspected";
    public const string NoMatch = "NoMatch";
    public const string DeviceUntrusted = "DeviceUntrusted";
    public const string LocationMissing = "LocationMissing";
    public const string FramesInvalid = "FramesInvalid";
    // Error rows: no answer could be had (not a verdict about the person).
    public const string Error = "Error";
    public const string PayloadGone = "PayloadGone";
    public const string FramesGone = "FramesGone";
    public const string IntegrityDown = "IntegrityDown";
    public const string PhotosGone = "PhotosGone";
    public const string ModelFailed = "ModelFailed";
}
