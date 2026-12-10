using Microsoft.Extensions.Options;

namespace Tollgate.Routing;

/// <summary>
/// One provider from configuration: <c>Providers:{name}:BaseUrl</c> and <c>Providers:{name}:ApiKey</c>. Addresses come from
/// configuration only, never from the database or a request (ADR-10, FR-RT-05), so the configured set is the allow-list.
/// </summary>
public sealed class ProviderEndpoint
{
    /// <summary>The OpenAI-compatible base address, for example https://api.example.com/v1.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>The provider credential, from the secret store. Optional for a local provider.</summary>
    public string? ApiKey { get; set; }
}

public sealed class ProvidersOptions
{
    public const string Section = "Providers";
    public Dictionary<string, ProviderEndpoint> Endpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Time limits of a provider call (FR-RT-04).</summary>
public sealed class RoutingOptions
{
    public const string Section = "Routing";
    public int ConnectTimeoutMs { get; set; } = 5_000;
    public int FirstByteTimeoutMs { get; set; } = 30_000;
    public int IdleTimeoutMs { get; set; } = 30_000;
    public int TotalTimeoutMs { get; set; } = 300_000;
}

public sealed class ProviderRegistry(IOptions<ProvidersOptions> options)
{
    /// <summary>The chat completions address and credential of a provider; null when it is not configured.</summary>
    public (Uri ChatCompletions, string? ApiKey)? Resolve(string provider)
    {
        if (!options.Value.Endpoints.TryGetValue(provider, out var endpoint)) return null;
        if (!Uri.TryCreate(endpoint.BaseUrl?.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        return (uri, string.IsNullOrWhiteSpace(endpoint.ApiKey) ? null : endpoint.ApiKey);
    }

    public IEnumerable<string> Names => options.Value.Endpoints.Keys;
}
