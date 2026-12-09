using CloudinaryDotNet;
using HttpMethod = System.Net.Http.HttpMethod;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Configuration;
using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

public sealed class FacePhotoStore : IFacePhotoStore
{
    private const string UploadFileName = "photo.jpg";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private readonly Cloudinary _cloudinary;
    private readonly FaceStoreOptions _options;
    private readonly SemaphoreSlim _decodeGate;

    public FacePhotoStore(IConfiguration configuration)
    {
        FaceStoreConfig.Validate(configuration);
        _cloudinary = new Cloudinary(new Account(FaceStoreConfig.CloudName(configuration), FaceStoreConfig.ApiKey(configuration), FaceStoreConfig.ApiSecret(configuration)));
        _cloudinary.Api.Secure = true;
        _options = FaceStoreOptions.From(configuration);
        _decodeGate = new SemaphoreSlim(_options.DecodePermits, _options.DecodePermits);
    }

    internal PhotoService.ImageProcessOptions Preset => new(
        _options.BoxPx, _options.BoxPx, false, _options.TargetBytes, _options.HardMaxBytes, _options.PixelCap, true);

    internal async Task<MemoryStream> PrepareAsync(Stream input, CancellationToken ct = default)
        => await PhotoService.ProcessImageOwnGateAsync(input, Preset, _decodeGate, TimeSpan.FromSeconds(_options.DecodeWaitSeconds), ct);

    public async Task<string> SaveFrameAsync(Guid userId, Guid checkId, Stream input, CancellationToken ct = default)
    {
        var processed = await PrepareAsync(input, ct);
        var publicId = FacePhotoPaths.NewFrameId(userId, checkId);
        Task<string> upload;
        try
        {
            ct.ThrowIfCancellationRequested();
            upload = UploadAsync(publicId, processed);
        }
        catch
        {
            processed.Dispose();
            throw;
        }
        _ = upload.ContinueWith(_ => processed.Dispose(), TaskScheduler.Default);
        try
        {
            return await upload.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (!upload.IsCompleted)
        {
            _ = upload.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) _ = DeleteAsync(publicId).ContinueWith(d => _ = d.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }, TaskScheduler.Default);
            throw;
        }
    }

    public async Task<byte[]?> ReadAsync(Guid userId, string publicId, CancellationToken ct = default)
    {
        var url = SignedUrl(userId, publicId);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.DownloadSeconds));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new FaceStoreException($"Face picture download failed with status {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > _options.HardMaxBytes) throw new FaceStoreException("Stored face picture is larger than allowed.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > _options.HardMaxBytes) throw new FaceStoreException("Stored face picture is larger than allowed.");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (HttpRequestException ex)
        {
            throw new FaceStoreException("Face picture download failed.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new FaceStoreException("Face picture download timed out.", ex);
        }
    }

    public string SignedUrl(Guid userId, string publicId)
    {
        if (!FacePhotoPaths.Belongs(publicId, userId)) throw new ArgumentException("Not a face picture of this user.", nameof(publicId));
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(FacePhotoPaths.SignedUrlSeconds).ToUnixTimeSeconds();
        return _cloudinary.DownloadPrivate(publicId, attachment: false, format: "jpg", type: FacePhotoPaths.DeliveryType, expiresAt: expiresAt);
    }

    public async Task<string> CopyToApprovedAsync(Guid userId, string framePath, CancellationToken ct = default)
    {
        if (!FacePhotoPaths.IsFrame(framePath, userId)) throw new ArgumentException("Not a face frame of this user.", nameof(framePath));
        var bytes = await ReadAsync(userId, framePath, ct) ?? throw new FaceStoreException("The frame to approve is gone.");
        using var stream = new MemoryStream(bytes);
        return await UploadAsync(FacePhotoPaths.NewApprovedId(userId), stream);
    }

    public async Task DeleteAsync(string publicId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(publicId)) return;
        if (!IsFaceAssetPath(publicId)) throw new ArgumentException("Not a face asset path.", nameof(publicId));
        var result = await _cloudinary.DestroyAsync(new DeletionParams(publicId) { Type = FacePhotoPaths.DeliveryType, Invalidate = true });
        // "ok" and "not found" both mean the file is gone; a refused call is an Error.
        if (result.Error != null) throw new FaceStoreException($"Cloudinary face delete failed: {result.Error.Message}");
    }

    public async Task DeleteAllForUserAsync(Guid userId, CancellationToken ct = default)
    {
        try
        {
            await CloudinaryPrefixDeleter.DeleteAsync(_cloudinary, FacePhotoPaths.FramesRoot(userId), FacePhotoPaths.DeliveryType);
            await CloudinaryPrefixDeleter.DeleteAsync(_cloudinary, FacePhotoPaths.ApprovedFolder(userId), FacePhotoPaths.DeliveryType);
        }
        catch (InvalidOperationException ex) when (ex is not FaceStoreException)
        {
            throw new FaceStoreException(ex.Message, ex);
        }
    }

    public async Task<bool> PingAsync()
    {
        try
        {
            return (await _cloudinary.PingAsync()).Error == null;
        }
        catch
        {
            return false;
        }
    }

    // A path the sweeper may delete: bakhli/user_{guid}/face/... or face_approved/... only.
    internal static bool IsFaceAssetPath(string path)
    {
        const string head = "bakhli/user_";
        if (!path.StartsWith(head, StringComparison.Ordinal)) return false;
        var slash = path.IndexOf('/', head.Length);
        return slash > 0 && Guid.TryParse(path.AsSpan(head.Length, slash - head.Length), out var id) && FacePhotoPaths.Belongs(path, id);
    }

    private async Task<string> UploadAsync(string publicId, Stream content)
    {
        var result = await _cloudinary.UploadAsync(new ImageUploadParams
        {
            File = new FileDescription(UploadFileName, content),
            PublicId = publicId,
            Type = FacePhotoPaths.DeliveryType,
            Overwrite = false,
        });
        if (result.Error != null) throw new FaceStoreException($"Cloudinary face upload failed: {result.Error.Message}");
        return publicId;
    }
}
