using Tollgate.Core.Model;
using Tollgate.Routing;

namespace Tollgate.Gateway.Proxy;

/// <summary>
/// The error contract of the proxy (PRD sections 6 and 14): the OpenAI error envelope with a stable code, and a tollgate
/// object with the request identifier and details. Every response carries x-tollgate-request-id.
/// </summary>
internal static class ProxyErrors
{
    public const string InvalidRequest = "invalid_request_error";
    public const string ServerError = "server_error";
    public const string RateLimit = "rate_limit_error";
    /// <summary>The OpenAI type of a spent quota; the code budget_exceeded says which (PRD section 14, example).</summary>
    public const string InsufficientQuota = "insufficient_quota";
    private const string RequestIdItem = "tollgate.requestId";

    /// <summary>Assigns the request identifier. The same value is the id of the ledger row (D-18).</summary>
    public static Guid Begin(HttpContext http)
    {
        var id = Guid.CreateVersion7();
        http.Items[RequestIdItem] = id;
        http.Response.Headers[ProxyEndpoints.RequestIdHeader] = Format(id);
        return id;
    }

    public static string Format(Guid id) => $"req_{id:N}";

    public static string? RequestId(HttpContext http) => http.Items[RequestIdItem] is Guid id ? Format(id) : null;

    public static Task InvalidKey(HttpContext http) =>
        WriteAsync(http, 401, InvalidRequest, ErrorCodes.InvalidApiKey,
            "The API key is missing, unknown, revoked or expired. Send a Tollgate virtual key as 'Authorization: Bearer tg_...'.");

    public static Task ProviderUnavailable(HttpContext http, string alias, ForwardResult result) =>
        WriteAsync(http, 503, ServerError, ErrorCodes.ProviderUnavailable,
            $"No provider target of '{alias}' could answer. Retry with back-off.", null,
            new() { ["reason"] = Reason(result.Failure), ["providerStatus"] = result.ProviderStatus });

    public static Task WriteAsync(HttpContext http, int status, string type, string? code, string message, string? param = null,
        Dictionary<string, object?>? details = null)
    {
        var tollgate = new Dictionary<string, object?> { ["requestId"] = RequestId(http) };
        foreach (var (k, v) in details ?? []) tollgate[k] = v;
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error = new { message, type, code, param, tollgate } }, http.RequestAborted);
    }

    private static string Reason(UpstreamFailure? failure) => failure switch
    {
        UpstreamFailure.NotConfigured => "not_configured",
        UpstreamFailure.Unreachable => "unreachable",
        UpstreamFailure.Timeout => "timeout",
        UpstreamFailure.RateLimited => "rate_limited",
        _ => "server_error",
    };
}
