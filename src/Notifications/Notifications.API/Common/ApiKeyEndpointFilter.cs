using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Notifications.API.Common;

/// <summary>
/// Authenticates internal producer requests via the <c>X-Api-Key</c> header using constant-time comparison,
/// short-circuiting with <c>401 Unauthorized</c> when missing or invalid.
/// </summary>
public sealed class ApiKeyEndpointFilter(IOptions<InternalApiKeyOptions> options) : IEndpointFilter
{
    private readonly byte[] _expectedKeyBytes = Encoding.UTF8.GetBytes(options.Value.ApiKey);

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!context.HttpContext.Request.Headers.TryGetValue(InternalApiKeyOptions.HeaderName, out StringValues providedValues)
            || providedValues.Count != 1)
        {
            return ValueTask.FromResult<object?>(TypedResults.Unauthorized());
        }

        byte[] providedBytes = Encoding.UTF8.GetBytes(providedValues.ToString());
        if (!CryptographicOperations.FixedTimeEquals(providedBytes, _expectedKeyBytes))
        {
            return ValueTask.FromResult<object?>(TypedResults.Unauthorized());
        }

        return next(context);
    }
}
