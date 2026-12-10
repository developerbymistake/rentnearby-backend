using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Middleware;
using RentNearBy.Core.DTOs.Responses;

namespace RentNearBy.Tests.Api;

public class ErrorHandlingMiddlewareTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string GenericMessage = "An error occurred while processing your request.";

    private static async Task<(HttpContext Context, ApiResponse<object> Body)> RunAsync(Exception exception)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ErrorHandlingMiddleware(_ => throw exception, NullLogger<ErrorHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<ApiResponse<object>>(context.Response.Body, Web);
        Assert.NotNull(body);
        return (context, body);
    }

    public static TheoryData<Exception, int, string, string> Mappings => new()
    {
        { new ArgumentException("secret"), 400, "ValidationException", "Invalid request." },
        { new ArgumentNullException("p", "secret"), 400, "ValidationException", "Invalid request." },
        { new ArgumentOutOfRangeException("year", "secret"), 400, "ValidationException", "Invalid request." },
        { new UnauthorizedAccessException("secret"), 500, "InternalServerError", GenericMessage },
        { new KeyNotFoundException("secret key"), 404, "NotFoundException", "Not found." },
        { new FileNotFoundException("secret /app/keys"), 404, "NotFoundException", "Not found." },
        { new InvalidOperationException("secret"), 500, "InternalServerError", GenericMessage },
        { new Exception("secret"), 500, "InternalServerError", GenericMessage },
    };

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task InvokeAsync_Exception_MappedEnvelope(Exception exception, int status, string type, string message)
    {
        var (context, body) = await RunAsync(exception);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal(status.ToString(), body.Status);
        Assert.Equal(status, body.Code);
        Assert.NotNull(body.Error);
        Assert.Equal(type, body.Error.Type);
        if (status is 500 or 400 or 404)
        {
            Assert.StartsWith(message + " Ref ", body.Error.Message);
            Assert.DoesNotContain("secret", body.Error.Message);
        }
        else
        {
            Assert.Equal(message, body.Error.Message);
        }
        Assert.Null(body.Data);
        Assert.True(body.Timestamp > 0);
    }

    // The app reads these names; a handler answer uses the same ones.
    [Fact]
    public async Task InvokeAsync_Envelope_UsesTheLowerCaseNames()
    {
        var (context, _) = await RunAsync(new RentNearBy.Infrastructure.Services.PhotoBusyException());

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["data", "status", "code", "timestamp", "error"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("PhotoBusy", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetProperty("message").GetString()));
    }

    [Fact]
    public async Task InvokeAsync_ServerError_DoesNotLeakMessage()
    {
        var (context, _) = await RunAsync(new InvalidOperationException("db password is hunter2"));

        context.Response.Body.Position = 0;
        var raw = await new StreamReader(context.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("hunter2", raw);
    }

    [Fact]
    public async Task InvokeAsync_NoException_CallsNextOnceAndLeavesResponse()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var calls = 0;
        var middleware = new ErrorHandlingMiddleware(_ =>
        {
            calls++;
            return Task.CompletedTask;
        }, NullLogger<ErrorHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(1, calls);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
    }
}
