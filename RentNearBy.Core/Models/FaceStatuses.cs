namespace RentNearBy.Core.Models;

internal static class FaceSqlList
{
    public static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

public static class FaceStatuses
{
    public const string None = "None";
    public const string Checking = "Checking";
    public const string Review = "Review";
    public const string Verified = "Verified";
    public const string Rejected = "Rejected";

    public static readonly IReadOnlyList<string> All = [None, Checking, Review, Verified, Rejected];
    public static readonly string SqlList = FaceSqlList.List(All);
}

public static class FaceCheckStates
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string AutoRejected = "AutoRejected";
    public const string AwaitingAdmin = "AwaitingAdmin";
    public const string Approved = "Approved";
    public const string AdminRejected = "AdminRejected";
    public const string Retake = "Retake";
    public const string Error = "Error";

    public static readonly IReadOnlyList<string> All = [Queued, Running, AutoRejected, AwaitingAdmin, Approved, AdminRejected, Retake, Error];
    public static readonly string SqlList = FaceSqlList.List(All);
}

public static class CloudinaryDeliveryTypes
{
    public const string Upload = "upload";
    public const string Authenticated = "authenticated";

    public static readonly IReadOnlyList<string> All = [Upload, Authenticated];
    public static readonly string SqlList = FaceSqlList.List(All);
}

public static class CloudinaryAccounts
{
    public const string Main = "main";
    public const string Face = "face";

    public static readonly IReadOnlyList<string> All = [Main, Face];
    public static readonly string SqlList = FaceSqlList.List(All);
}
