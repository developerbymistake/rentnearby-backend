using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Api.Middleware;

// A user-facing write sets lock_timeout to 1 s; a write that could not get its row or advisory lock in that time
// (SQLSTATE 55P03) answers 429 TooManyRequests with Retry-After, never a 500. The app retries after the wait.
public class LockTimeoutMiddleware(RequestDelegate next, ILogger<LockTimeoutMiddleware> logger, EdgeMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(static state =>
        {
            DefaultRetryAfter(((HttpContext)state).Response);
            return Task.CompletedTask;
        }, context);
        try
        {
            await next(context);
        }
        catch (Exception ex) when (IsLockTimeout(ex) && !context.Response.HasStarted)
        {
            metrics.LockTimedOut();
            logger.LogWarning(EdgeLogEvents.LockTimeout, "outings.lock.timeout {Method} {Route}",
                context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);
            await WriteAsync(context);
        }
        catch (FeedBusyException) when (!context.Response.HasStarted)
        {
            logger.LogWarning("outings.feed.busy {Method} {Route}", context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);
            await WriteAsync(context);
        }
    }

    // Set by a handler whose 429 is a cap with no known end, so no wait is invented for it.
    public const string NoDefaultRetryKey = "retry-after.none";

    public static void StampRetryAfter(HttpContext http, TimeSpan? wait)
    {
        if (wait is { } known) http.Response.Headers["Retry-After"] = RateLimitRetry.Seconds(known).ToString();
        else http.Items[NoDefaultRetryKey] = true;
    }

    // A 429 that names no wait of its own is a lock wait a service answered as TooManyRequests: the app retries after 2 s.
    public static void DefaultRetryAfter(HttpResponse response)
    {
        if (response.StatusCode == StatusCodes.Status429TooManyRequests && !response.Headers.ContainsKey("Retry-After")
            && !response.HttpContext.Items.ContainsKey(NoDefaultRetryKey))
            response.Headers.RetryAfter = OutingRateLimits.LockTimeoutRetryAfterSeconds.ToString();
    }

    public static bool IsLockTimeout(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }) return true;
            if (e is not (DbUpdateException or InvalidOperationException or AggregateException or PostgresException)) return false;
        }
        return false;
    }

    public static Task WriteAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.ContentType = "application/json";
        context.Response.Headers.RetryAfter = OutingRateLimits.LockTimeoutRetryAfterSeconds.ToString();
        return context.Response.WriteAsync(JsonSerializer.Serialize(new ApiResponse<object>
        {
            Status = "429",
            Code = 429,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Error = new ApiError { Message = BuddyErrorTypes.MessageOf(BuddyErrorTypes.TooManyRequests), Type = BuddyErrorTypes.TooManyRequests },
        }));
    }
}

// JSON bodies of the traveller routes are small by contract (16 KB): a larger one is refused before it is read.
// Photo uploads are multipart and keep their own limit.
public class JsonBodyLimitMiddleware(RequestDelegate next)
{
    public const long MaxBytes = 16 * 1024;

    public static readonly string[] Prefixes =
    [
        "/api/v1/trips", "/api/v1/friends", "/api/v1/social", "/api/v1/requests", "/api/v1/notices",
        "/api/v1/taxi-requests", "/api/v1/admin-auth",
    ];

    public static bool Applies(HttpRequest request)
    {
        if (!(HttpMethods.IsPost(request.Method) || HttpMethods.IsPut(request.Method) || HttpMethods.IsPatch(request.Method)
              || HttpMethods.IsDelete(request.Method)))
            return false;
        if (request.HasFormContentType) return false;
        var path = request.Path;
        foreach (var prefix in Prefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (Applies(context.Request))
        {
            if (context.Request.ContentLength is > MaxBytes)
            {
                await WriteTooLargeAsync(context);
                return;
            }
            var feature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = MaxBytes;
        }
        await next(context);
    }

    private static Task WriteTooLargeAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(new ApiResponse<object>
        {
            Status = "413",
            Code = 413,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Error = new ApiError { Message = "Request is too large.", Type = "PayloadTooLarge" },
        }));
    }
}
