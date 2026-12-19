namespace Notifications.API.Common;

/// <summary>Configuration for authenticating internal producer calls to <c>/internal/*</c> endpoints.</summary>
public sealed class InternalApiKeyOptions
{
    public const string SectionName = "InternalAuth";
    public const string HeaderName = "X-Api-Key";

    public string ApiKey { get; set; } = string.Empty;
}
