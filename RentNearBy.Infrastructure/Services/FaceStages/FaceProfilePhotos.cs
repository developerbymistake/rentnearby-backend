using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Infrastructure.Services.FaceStages;

// The user's profile pictures by their stored URL, in position order. Only our own image host is fetched, and a redirect is never followed. A failed fetch is "no answer" (null), not "fewer photos".
public sealed class FaceProfilePhotos(IServiceScopeFactory scopes, HttpClient http, ILogger<FaceProfilePhotos> logger) : IFaceProfilePhotos
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    public static HttpClient NewClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

    public async Task<IReadOnlyList<FaceProfilePhoto>> LoadAsync(Guid userId, int max, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.UserPhotos.AsNoTracking().Where(p => p.UserId == userId).OrderBy(p => p.Position).Select(p => new { p.Id, p.PhotoUrl }).Take(max).ToListAsync(ct);
        var fetched = await Task.WhenAll(rows.Select(r => FetchAsync(r.PhotoUrl, ct)));
        // One failed fetch is a transient failure (the caller retries the run), not "the user has fewer photos".
        if (fetched.Any(f => f is null))
        {
            logger.LogWarning("face.photos.failed {Count}", fetched.Count(f => f is null));
            throw new FaceStageUnavailableException("photos");
        }
        return rows.Select((r, i) => new FaceProfilePhoto(r.Id, fetched[i]!)).ToList();
    }

    private async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        if (OutingFeedReader.OwnPhoto(url) is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Missed("host", 0);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FetchTimeout);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) return Missed("status", (int)response.StatusCode);
        if (response.Content.Headers.ContentLength > MaxBytes) return Missed("size", 0);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaxBytes) return Missed("size", 0);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private byte[]? Missed(string why, int status)
    {
        logger.LogWarning("face.photos.fetch {Why} {Status}", why, status);
        return null;
    }
}
