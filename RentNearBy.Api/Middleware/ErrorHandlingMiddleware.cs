using System.Net;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.PhotoSafety;

namespace RentNearBy.Api.Middleware;

public class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            var id = ShortId(context);
            if (ex is PhotoBusyException)
                logger.LogWarning("Photo decode gate busy {CorrelationId} {Method} {Route}", id, context.Request.Method, context.Request.Path.Value);
            else if (ex is InvalidPhotoException)
                logger.LogWarning("Invalid photo {CorrelationId} {Method} {Route}", id, context.Request.Method, context.Request.Path.Value);
            else if (ex is PhotoRejectedException or PhotoCheckUnavailableException)
                logger.LogWarning("{Refusal} {CorrelationId} {Method} {Route}", ex.GetType().Name, id, context.Request.Method, context.Request.Path.Value);
            else
                logger.LogError(ex, "Unhandled exception {CorrelationId} {Method} {Route}", id, context.Request.Method,
                    context.Request.Path.Value);
            if (context.Response.HasStarted) throw;
            await HandleExceptionAsync(context, ex, id);
        }
    }

    private static string ShortId(HttpContext context)
    {
        var id = context.TraceIdentifier ?? string.Empty;
        return id.Length > 8 ? id[^8..] : id;
    }

    private static Task HandleExceptionAsync(HttpContext context, Exception exception, string id)
    {
        var (code, type, message) = exception switch
        {
            // FB-27: framework text (parameter names, values) stays in the log; the body is a fixed line with the reference.
            InvalidPhotoException => (HttpStatusCode.BadRequest, "ValidationException", InvalidPhotoException.UserMessage),
            // Every upload shares the decode gate: a full gate past its wait answers 503 with Retry-After, never a 500.
            PhotoBusyException => (HttpStatusCode.ServiceUnavailable, "PhotoBusy", PhotoBusyException.UserMessage),
            PhotoRejectedException => (HttpStatusCode.UnprocessableEntity, PhotoRejectedException.ErrorType, PhotoRejectedException.UserMessage),
            PhotoCheckUnavailableException => (HttpStatusCode.ServiceUnavailable, PhotoCheckUnavailableException.ErrorType,
                PhotoCheckUnavailableException.UserMessage),
            ArgumentNullException or ArgumentException => (HttpStatusCode.BadRequest, "ValidationException", $"Invalid request. Ref {id}"),
            // The exception text can name a server path or a dictionary key; the app shows this message, so only the reference goes out.
            KeyNotFoundException or FileNotFoundException => (HttpStatusCode.NotFound, "NotFoundException", $"Not found. Ref {id}"),
            _ => (HttpStatusCode.InternalServerError, "InternalServerError",
                $"An error occurred while processing your request. Ref {id}")
        };
        context.Response.Headers["X-Correlation-Id"] = id;
        if (exception is PhotoBusyException) context.Response.Headers.RetryAfter = PhotoBusyException.RetryAfterSeconds.ToString();
        if (exception is PhotoCheckUnavailableException)
            context.Response.Headers.RetryAfter = PhotoCheckUnavailableException.RetryAfterSeconds.ToString();

        var response = new ApiResponse<object>
        {
            Data = exception is PhotoRejectedException { Photos: { } photos } ? new { photos } : null,
            Status = ((int)code).ToString(),
            Code = (int)code,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Error = new ApiError { Message = message, Type = type }
        };

        context.Response.StatusCode = (int)code;
        // The app's own JSON options, so this answer has the same names as every handler answer (error.type, data.photos).
        return context.Response.WriteAsJsonAsync(response, options: null, contentType: "application/json");
    }
}
