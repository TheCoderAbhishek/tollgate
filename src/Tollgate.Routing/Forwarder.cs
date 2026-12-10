using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tollgate.Core.Gateway;

namespace Tollgate.Routing;

/// <summary>Why a target could not serve a request. Each of these is a reason to try the next target (FR-RT-02, from Day 3).</summary>
public enum UpstreamFailure { NotConfigured, Unreachable, Timeout, ServerError, RateLimited }

/// <summary>The result of calling one target: an open call whose response the caller reads, or a failure.</summary>
public sealed record ForwardResult(UpstreamCall? Call, UpstreamFailure? Failure, int? ProviderStatus)
{
    public static ForwardResult Failed(UpstreamFailure failure, int? status = null) => new(null, failure, status);
}

/// <summary>
/// A hand-written forwarder on HttpClient (ADR-02). It builds a new request: none of the client's headers are copied, so its
/// Authorization header and cookies never reach the provider, and the provider's credential is added (FR-RT-06).
/// </summary>
public sealed class Forwarder(IHttpClientFactory clients, ProviderRegistry providers, IOptions<RoutingOptions> options, ILogger<Forwarder> logger)
{
    public const string HttpClientName = "providers";

    public async Task<ForwardResult> SendAsync(RouteTarget target, byte[] body, CancellationToken clientAborted)
    {
        if (providers.Resolve(target.Provider) is not { } endpoint)
        {
            logger.LogError("Provider {Provider} of a route has no valid Providers:{Provider}:BaseUrl", target.Provider, target.Provider);
            return ForwardResult.Failed(UpstreamFailure.NotConfigured);
        }

        var limits = options.Value;
        var call = new UpstreamCall(target, limits, clientAborted);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.ChatCompletions) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (endpoint.ApiKey is { } key) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        try
        {
            call.ArmFirstByte();
            var response = await clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, call.Token);
            var status = (int)response.StatusCode;
            if (status >= 500 || status == 429)
            {
                response.Dispose();
                await call.DisposeAsync();
                logger.LogWarning("Target {Target} answered {Status}", target.Label, status);
                return ForwardResult.Failed(status == 429 ? UpstreamFailure.RateLimited : UpstreamFailure.ServerError, status);
            }
            call.Attach(response);
            return new ForwardResult(call, null, status);
        }
        catch (OperationCanceledException) when (!clientAborted.IsCancellationRequested)
        {
            await call.DisposeAsync();
            logger.LogWarning("Target {Target} gave no answer within the time limit", target.Label);
            return ForwardResult.Failed(UpstreamFailure.Timeout);
        }
        catch (HttpRequestException ex)
        {
            // some handlers report a cancelled call as a request error: if the time limit fired, it is a timeout
            var failure = call.TimedOut ? UpstreamFailure.Timeout : UpstreamFailure.Unreachable;
            await call.DisposeAsync();
            logger.LogWarning("Target {Target} failed ({Failure}): {Error}", target.Label, failure, ex.HttpRequestError);
            return ForwardResult.Failed(failure);
        }
        catch
        {
            await call.DisposeAsync();
            throw;
        }
    }
}

/// <summary>
/// An open call to a provider and its time limits: first byte, silence between stream events, and the total (FR-RT-04).
/// The connect limit is set on the socket handler. Cancelled when the client disconnects.
/// </summary>
public sealed class UpstreamCall : IAsyncDisposable
{
    private readonly RoutingOptions _limits;
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _clientAborted;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();

    internal UpstreamCall(RouteTarget target, RoutingOptions limits, CancellationToken clientAborted)
    {
        Target = target;
        _limits = limits;
        _clientAborted = clientAborted;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(clientAborted);
    }

    public RouteTarget Target { get; }
    public HttpResponseMessage Response { get; private set; } = null!;
    public CancellationToken Token => _cts.Token;
    public TimeSpan Elapsed => _elapsed.Elapsed;

    /// <summary>A time limit fired; the client is still there.</summary>
    public bool TimedOut => _cts.IsCancellationRequested && !_clientAborted.IsCancellationRequested;

    internal void Attach(HttpResponseMessage response) => Response = response;

    /// <summary>Before the request is sent, and before the first stream event is read.</summary>
    public void ArmFirstByte() => Arm(_limits.FirstByteTimeoutMs);

    /// <summary>Before each later stream event.</summary>
    public void ArmIdle() => Arm(_limits.IdleTimeoutMs);

    /// <summary>Before reading a whole non-streaming body.</summary>
    public void ArmRemaining() => Arm(_limits.TotalTimeoutMs);

    private void Arm(int ms)
    {
        var remaining = TimeSpan.FromMilliseconds(_limits.TotalTimeoutMs) - _elapsed.Elapsed;
        var limit = TimeSpan.FromMilliseconds(ms);
        _cts.CancelAfter(remaining < limit ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1)) : limit);
    }

    public ValueTask DisposeAsync()
    {
        Response?.Dispose();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
