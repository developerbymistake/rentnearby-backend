using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Face;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed class PlayIntegrityClient : IFaceIntegrityVerifier, IDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/playintegrity";
    private const string Endpoint = "https://playintegrity.googleapis.com/v1/{0}:decodeIntegrityToken";
    private const int MaxTokenChars = 20_000;

    private readonly PlayIntegrityOptions _options;
    private readonly string _requiredLevel;
    private readonly ILogger<PlayIntegrityClient> _logger;
    private readonly HttpClient _http;
    private readonly Lazy<ICredential> _credential;
    private readonly IReadOnlySet<string> _digests;

    public PlayIntegrityClient(PlayIntegrityOptions options, string requiredLevel, ILogger<PlayIntegrityClient> logger, HttpClient? http = null)
    {
        _options = options;
        _requiredLevel = requiredLevel;
        _logger = logger;
        _http = http ?? new HttpClient();
        _digests = options.CertDigests.Select(PlayIntegrityEvaluator.Normalise).ToHashSet(StringComparer.Ordinal);
        _credential = new Lazy<ICredential>(() =>
        {
            var google = !string.IsNullOrWhiteSpace(options.ServiceAccountJson) ? GoogleCredential.FromJson(options.ServiceAccountJson) : GoogleCredential.FromFile(options.ServiceAccountJsonPath!);
            return google.CreateScoped(Scope);
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public async Task<IntegrityVerdict> VerifyAsync(string? token, string expectedNonce, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenChars) return new IntegrityVerdict(IntegrityOutcome.Untrusted, "no token");
        if (!_options.IsConfigured) return new IntegrityVerdict(IntegrityOutcome.Unavailable, "not configured");
        try
        {
            var bearer = await ((ITokenAccess)_credential.Value).GetAccessTokenForRequestAsync(cancellationToken: ct);
            using var request = new HttpRequestMessage(HttpMethod.Post, string.Format(Endpoint, Uri.EscapeDataString(_options.PackageName)))
            {
                Content = new StringContent(JsonSerializer.Serialize(new { integrity_token = token }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var failed = Failure(response.StatusCode);
                var detail = failed.Outcome == IntegrityOutcome.Unavailable ? ErrorDetail(await response.Content.ReadAsStringAsync(ct)) : "-";
                _logger.LogWarning("face.integrity.failed {Status} {Outcome} {Detail}", (int)response.StatusCode, failed.Outcome, detail);
                return failed;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("tokenPayloadExternal", out var payload)) return new IntegrityVerdict(IntegrityOutcome.Untrusted, "no payload");
            return PlayIntegrityEvaluator.Evaluate(payload, expectedNonce, _options.PackageName, _digests, _requiredLevel, DateTime.UtcNow, TimeSpan.FromSeconds(_options.MaxTokenAgeSeconds));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Google's sign-in error code (for example invalid_grant): a bad or revoked service account.
            var signIn = (ex as Google.Apis.Auth.OAuth2.Responses.TokenResponseException)?.Error?.Error ?? "-";
            _logger.LogWarning("face.integrity.unavailable {Kind} {Code}", ex.GetType().Name, signIn);
            return new IntegrityVerdict(IntegrityOutcome.Unavailable, "call failed");
        }
    }

    // Google's own error status and text (API disabled, project not linked, no permission): our server config, nothing about the user.
    private static string ErrorDetail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var error = doc.RootElement.GetProperty("error");
            var text = $"{error.GetProperty("status").GetString()}: {error.GetProperty("message").GetString()}";
            return text.Length > 300 ? text[..300] : text;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "-";
        }
    }

    // 400 INVALID_ARGUMENT: Google cannot decode the token, a definite negative about the client. Every other failure (401, 403, 404, 429, 5xx) may be OUR
    // config or quota, so it is "no answer" (retried, then Error), never a verdict: a wrong package or key must not reject real users.
    public static IntegrityVerdict Failure(HttpStatusCode status)
        => status == HttpStatusCode.BadRequest
            ? new IntegrityVerdict(IntegrityOutcome.Untrusted, "token")
            : new IntegrityVerdict(IntegrityOutcome.Unavailable, "google " + (int)status);

    public void Dispose() => _http.Dispose();
}

public sealed class BypassFaceIntegrityVerifier : IFaceIntegrityVerifier
{
    public Task<IntegrityVerdict> VerifyAsync(string? token, string expectedNonce, CancellationToken ct = default)
        => Task.FromResult(new IntegrityVerdict(IntegrityOutcome.Trusted, "bypass"));
}
