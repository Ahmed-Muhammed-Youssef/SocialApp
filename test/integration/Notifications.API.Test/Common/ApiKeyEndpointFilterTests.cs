using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Notifications.API.Common;

namespace Notifications.API.Test.Common;

/// <summary>Fast unit tests for <see cref="ApiKeyEndpointFilter"/>; no Docker.</summary>
public sealed class ApiKeyEndpointFilterTests
{
    private const string ValidKey = "test-internal-api-key";

    private readonly ApiKeyEndpointFilter _filter = new(
        Options.Create(new InternalApiKeyOptions { ApiKey = ValidKey }));

    [Fact]
    public async Task InvokeAsync_ReturnsUnauthorized_WhenHeaderIsMissing()
    {
        var context = new DefaultEndpointFilterInvocationContext(new DefaultHttpContext());
        bool nextCalled = false;

        object? result = await _filter.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.False(nextCalled);
        Assert.IsType<UnauthorizedHttpResult>(result);
    }

    [Fact]
    public async Task InvokeAsync_ReturnsUnauthorized_WhenApiKeyIsWrong()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[InternalApiKeyOptions.HeaderName] = "wrong-key";
        var context = new DefaultEndpointFilterInvocationContext(httpContext);
        bool nextCalled = false;

        object? result = await _filter.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.False(nextCalled);
        Assert.IsType<UnauthorizedHttpResult>(result);
    }

    [Fact]
    public async Task InvokeAsync_ReturnsUnauthorized_WhenMultipleApiKeyHeadersAreSent()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Append(InternalApiKeyOptions.HeaderName, ValidKey);
        httpContext.Request.Headers.Append(InternalApiKeyOptions.HeaderName, ValidKey);
        var context = new DefaultEndpointFilterInvocationContext(httpContext);
        bool nextCalled = false;

        object? result = await _filter.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.False(nextCalled);
        Assert.IsType<UnauthorizedHttpResult>(result);
    }

    [Fact]
    public async Task InvokeAsync_CallsNext_WhenApiKeyMatches()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[InternalApiKeyOptions.HeaderName] = ValidKey;
        var context = new DefaultEndpointFilterInvocationContext(httpContext);
        bool nextCalled = false;

        object? result = await _filter.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(TypedResults.Created());
        });

        Assert.True(nextCalled);
        Assert.IsType<Created>(result);
    }
}
