using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Face;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.FaceApi;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Face;

public static class FaceHandlers
{
    private const string IdempotencyHeader = "Idempotency-Key";
    private const string MetaField = "meta";
    private static readonly JsonSerializerOptions MetaJson = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };

    public static Task<IResult> Status(ClaimsPrincipal principal, FaceService face, IRateLimitService limiter, HttpContext http)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => Respond(http, await face.StatusAsync(me)));

    public static async Task<IResult> StartSession(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FaceSessionRequest? request,
        ClaimsPrincipal principal, FaceService face, IRateLimitService limiter, HttpContext http)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        return Respond(http, await face.StartSessionAsync(me, request?.DeviceId, SocialHttp.ClientIpKey(http)));
    }

    public static async Task<IResult> SubmitFrames(
        Guid sessionId, HttpRequest request, ClaimsPrincipal principal, FaceService face, IRateLimitService limiter,
        IOptions<FaceOptions> options, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;

        if (!FaceRules.TryParseKey(request.Headers[IdempotencyHeader].ToString(), out var keySession, out var attempt) || keySession != sessionId
            || !request.HasFormContentType)
        {
            LogRefused(http, SocialErrorTypes.FaceFramesInvalid, "key_or_content_type");
            return SocialHttp.Error(SocialErrorTypes.FaceFramesInvalid);
        }

        // The cheap refusals run before the body is read: a disabled switch, a full queue or a dead session never buffers a frame.
        var pre = await face.PrecheckAsync(me, sessionId, attempt);
        if (pre.Answer is { } early) return early.Ok ? Accepted(early) : Respond(http, early);

        var o = options.Value;
        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
        {
            var refused = await face.MalformedBodyAsync(me);
            LogRefused(http, SocialErrorTypes.FaceFramesInvalid, ex.GetType().Name);
            return ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
                ? Results.StatusCode(StatusCodes.Status413PayloadTooLarge)
                : Respond(http, refused);
        }
        var files = form.Files.Where(f => f.Name is "frame[]" or "frame").ToList();
        // Nothing is read into memory that would not pass the shape rule anyway; an empty list is refused by the service.
        var frames = new List<byte[]>(files.Count);
        if (files.Count <= o.FrameMax && files.Sum(f => f.Length) <= o.FrameMaxBytes)
            foreach (var file in files)
            {
                using var buffer = new MemoryStream((int)file.Length);
                await file.CopyToAsync(buffer, ct);
                frames.Add(buffer.ToArray());
            }
        var result = await face.SubmitAsync(new FaceSubmission(me, sessionId, attempt, frames, ParseMeta(form[MetaField].ToString(), o)), pre.Session);
        return result.Ok ? Accepted(result) : Respond(http, result);
    }

    private static IResult Accepted(BuddyResult<FaceAcceptedDto> result)
        => Results.Json(new ApiResponse<FaceAcceptedDto> { Data = result.Value, Status = "202", Code = 202, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, statusCode: StatusCodes.Status202Accepted);

    private const string CheckNotFound = "Check not found";

    public static Task<IResult> Check(Guid checkId, ClaimsPrincipal principal, FaceService face, IRateLimitService limiter, HttpContext http)
        => SocialHttp.ReadAsync(principal, limiter, http, async me =>
            await face.CheckAsync(me, checkId) is { } status ? OkResponse(status) : NotFoundResponse(CheckNotFound));

    private static void LogRefused(HttpContext http, string type, string source)
    {
        var logger = http.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("RentNearBy.Face");
        if (logger is null) return;
        logger.LogWarning("face.request.refused {Reason} {Kind}", type, source);
    }

    internal static FaceMetaRequest? ParseMeta(string raw, FaceOptions o)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > o.MetaMaxBytes) return null;
        try
        {
            return JsonSerializer.Deserialize<FaceMetaRequest>(raw, MetaJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Respond<T>(HttpContext http, BuddyResult<T> result)
    {
        if (result.Ok) return OkResponse(result.Value!);
        LogRefused(http, result.ErrorType!, "service");
        SocialHttp.StampWait(http, result.ErrorData);
        return SocialHttp.Error(result.ErrorType!, result.ErrorData);
    }
}
