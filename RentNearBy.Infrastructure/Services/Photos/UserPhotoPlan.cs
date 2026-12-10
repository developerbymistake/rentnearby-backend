using System.Text.Json;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Services.Photos;

public readonly record struct PhotoPlanItem(Guid? ExistingId, string? NewKey);

public sealed record PhotoPlanParse(IReadOnlyList<PhotoPlanItem>? Items, string? ErrorType);

public sealed record NewPhoto(string Url, string FilePath);

public sealed record FinalPhoto(Guid Id, string Url, string Path, DateTime CreatedAt, bool RecheckDue = false, bool IsNew = false);

public static class UserPhotoPlan
{
    public const int MaxPlanChars = 1000;
    public static readonly IReadOnlyList<string> NewKeys = ["new1", "new2", "new3"];

    public static PhotoPlanParse Parse(string? json, IReadOnlyCollection<string> fileNames)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxPlanChars) return Fail(SocialErrorTypes.PhotoPlanInvalid);
        if (fileNames.Count != fileNames.Distinct(StringComparer.Ordinal).Count()) return Fail(SocialErrorTypes.PhotoPlanInvalid);
        var items = new List<PhotoPlanItem>();
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return Fail(SocialErrorTypes.PhotoPlanInvalid);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Count() != 1) return Fail(SocialErrorTypes.PhotoPlanInvalid);
                var prop = e.EnumerateObject().First();
                if (prop.Value.ValueKind != JsonValueKind.String) return Fail(SocialErrorTypes.PhotoPlanInvalid);
                var text = prop.Value.GetString();
                if (prop.Name == "id")
                {
                    if (!Guid.TryParse(text, out var id) || id == Guid.Empty || !ids.Add(id)) return Fail(SocialErrorTypes.PhotoPlanInvalid);
                    items.Add(new PhotoPlanItem(id, null));
                }
                else if (prop.Name == "new")
                {
                    if (text is null || !NewKeys.Contains(text) || !keys.Add(text) || !fileNames.Contains(text)) return Fail(SocialErrorTypes.PhotoPlanInvalid);
                    items.Add(new PhotoPlanItem(null, text));
                }
                else return Fail(SocialErrorTypes.PhotoPlanInvalid);
            }
        }
        catch (JsonException)
        {
            return Fail(SocialErrorTypes.PhotoPlanInvalid);
        }
        if (fileNames.Any(n => !keys.Contains(n))) return Fail(SocialErrorTypes.PhotoPlanInvalid);
        if (items.Count > SocialLimits.PhotosMax) return Fail(SocialErrorTypes.PhotosMax);
        if (items.Count < SocialLimits.PhotosMin) return Fail(SocialErrorTypes.PhotosMinimum);
        return new PhotoPlanParse(items, null);
    }

    public static IReadOnlyList<FinalPhoto>? Resolve(
        IReadOnlyList<UserPhotoRow> stored, IReadOnlyList<PhotoPlanItem> items, IReadOnlyDictionary<string, NewPhoto> uploaded)
    {
        var final = new List<FinalPhoto>(items.Count);
        foreach (var item in items)
        {
            if (item.ExistingId is { } id)
            {
                var row = stored.FirstOrDefault(r => r.Id == id);
                if (row is null) return null;
                final.Add(new FinalPhoto(row.Id, row.PhotoUrl, row.FilePath, row.CreatedAt, row.FaceRecheckDue));
            }
            else
            {
                if (item.NewKey is null || !uploaded.TryGetValue(item.NewKey, out var fresh)) return null;
                final.Add(new FinalPhoto(Guid.NewGuid(), fresh.Url, fresh.FilePath, DateTime.UtcNow, IsNew: true));
            }
        }
        return final;
    }

    public static IReadOnlyList<FinalPhoto>? AfterRemove(IReadOnlyList<UserPhotoRow> stored, Guid photoId)
    {
        if (stored.All(r => r.Id != photoId)) return null;
        return stored.Where(r => r.Id != photoId).OrderBy(r => r.Position)
            .Select(r => new FinalPhoto(r.Id, r.PhotoUrl, r.FilePath, r.CreatedAt, r.FaceRecheckDue)).ToList();
    }

    // A verified user keeps the tick here: new photos are marked and compared with the verified face afterwards. A check that is still
    // running or waiting is restarted when the Main photo changes or a compared photo goes.
    public static bool ResetNeeded(IReadOnlyList<UserPhotoRow> stored, IReadOnlyList<FinalPhoto> final, string faceStatus)
    {
        if (stored.Count == 0) return false;
        // A tick on a profile with no photo means nothing (only an admin removal can get here).
        if (faceStatus == FaceStatuses.Verified) return final.Count == 0;
        var oldIds = stored.OrderBy(r => r.Position).Select(r => r.Id).ToList();
        if (final.Count == 0 || final[0].Id != oldIds[0]) return true;
        var finalIds = final.Select(f => f.Id).ToHashSet();
        return oldIds.Any(id => !finalIds.Contains(id));
    }

    public static bool RecheckDue(FinalPhoto photo, string faceStatus) => faceStatus == FaceStatuses.Verified && (photo.IsNew || photo.RecheckDue);

    public static IReadOnlyList<string> RemovedPaths(IReadOnlyList<UserPhotoRow> stored, string? mirrorPath, IReadOnlyList<FinalPhoto> final)
    {
        var keep = final.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return stored.Select(r => r.FilePath).Append(mirrorPath).Where(p => !string.IsNullOrEmpty(p) && !keep.Contains(p!))
            .Select(p => p!).Distinct(StringComparer.Ordinal).ToList();
    }

    private static PhotoPlanParse Fail(string type) => new(null, type);
}
