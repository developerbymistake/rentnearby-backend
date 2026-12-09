using System.Collections.Concurrent;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Tests.Support;

// Hand-written IFacePhotoStore: keeps the pictures in memory, records saves, copies and deletes, or fails like a Cloudinary outage.
public sealed class RecordingFacePhotoStore(Exception? throwOnSave = null) : IFacePhotoStore
{
    public ConcurrentDictionary<string, byte[]> Files { get; } = new();
    public ConcurrentQueue<string> Saved { get; } = new();
    public ConcurrentQueue<string> Copied { get; } = new();
    public ConcurrentQueue<string> Deleted { get; } = new();
    public ConcurrentQueue<Guid> UserDeletes { get; } = new();
    public Exception? ThrowOnDelete { get; set; }

    public async Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default)
    {
        if (throwOnSave != null) throw throwOnSave;
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer, ct);
        var path = FacePhotoPaths.NewFrameId(userId, checkId);
        Files[path] = buffer.ToArray();
        Saved.Enqueue(path);
        return path;
    }

    public Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default)
    {
        if (!FacePhotoPaths.Belongs(publicId, userId)) throw new ArgumentException("Not a face picture of this user.", nameof(publicId));
        return Task.FromResult(Files.TryGetValue(publicId, out var bytes) ? bytes : null);
    }

    public string SignedUrl(Guid userId, string publicId)
    {
        if (!FacePhotoPaths.Belongs(publicId, userId)) throw new ArgumentException("Not a face picture of this user.", nameof(publicId));
        return $"https://api.cloudinary.test/signed/{publicId}?expires_at={DateTimeOffset.UtcNow.AddSeconds(FacePhotoPaths.SignedUrlSeconds).ToUnixTimeSeconds()}";
    }

    public async Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default)
    {
        var bytes = await ReadAsync(userId, framePath, ct) ?? throw new FaceStoreException("The frame to approve is gone.");
        var path = FacePhotoPaths.NewApprovedId(userId);
        Files[path] = bytes;
        Copied.Enqueue(path);
        return path;
    }

    public Task DeleteAsync(string publicId, CancellationToken ct = default)
    {
        if (ThrowOnDelete != null) throw ThrowOnDelete;
        Files.TryRemove(publicId, out _);
        Deleted.Enqueue(publicId);
        return Task.CompletedTask;
    }

    public Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default)
    {
        foreach (var key in Files.Keys.Where(k => k.StartsWith(FacePhotoPaths.UserPrefix(userId), StringComparison.Ordinal))) Files.TryRemove(key, out _);
        UserDeletes.Enqueue(userId);
        return Task.CompletedTask;
    }

    public Task<bool> PingAsync() => Task.FromResult(true);
}
