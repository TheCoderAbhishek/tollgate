using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Tollgate.Accounting;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Gateway.Hosting;
using Tollgate.Guardrails;
using Tollgate.Routing;

namespace Tollgate.Gateway.Proxy;

/// <summary>The singletons of the proxy path, resolved once per request.</summary>
internal sealed record ProxyServices(
    KeyAuthenticator Keys, PolicyCache Cache, KeyRateLimiter Limits, FailedAuthLimiter FailedAuth, BudgetTracker Budgets,
    GuardrailPipeline Guardrails, Forwarder Forwarder, CircuitBreaker Breaker, LedgerWriter Ledger, IOptions<LimitsOptions> Options, TimeProvider Clock);

/// <summary>
/// The proxy API (FR-PX-01..07): OpenAI-shaped chat completions and model list, authenticated by a virtual key.
/// Stages run in the fixed order of PRD section 6: authenticate, admit, guard, route; then the exchange is accounted.
/// </summary>
public static class ProxyEndpoints
{
    public const string RequestIdHeader = "x-tollgate-request-id";
    public const string ServedByHeader = "x-tollgate-served-by";
    public const string CostHeader = "x-tollgate-cost-usd";
    public const string BudgetRemainingHeader = "x-tollgate-budget-remaining-usd";
    public const string RemainingRequestsHeader = "x-ratelimit-remaining-requests";
    public const string RemainingTokensHeader = "x-ratelimit-remaining-tokens";
    public const string GuardrailsHeader = "x-tollgate-guardrails";
    /// <summary>Status recorded for a client that left before the response was complete (no response was sent).</summary>
    public const int ClientClosedStatus = 499;
    private const int MaxJsonDepth = 64;
    private static readonly string[] OutputLimitFields = ["max_completion_tokens", "max_tokens"];

    public static void MapProxy(this WebApplication app)
    {
        // the proxy follows the OpenAI specification, so it is left out of the admin API description
        var v1 = app.MapGroup("/v1").AllowAnonymous().ExcludeFromDescription();
        v1.MapPost("/chat/completions", ChatCompletionsAsync);
        v1.MapGet("/models", ModelsAsync);
    }

    private static async Task ChatCompletionsAsync(HttpContext http, ProxyServices s, ILoggerFactory loggers)
    {
        var x = new ProxyExchange(ProxyErrors.Begin(http), s.Clock.GetUtcNow());
        var log = loggers.CreateLogger("Tollgate.Proxy");
        var ct = http.RequestAborted;
        try
        {
            await HandleAsync(http, x, s, log, ct);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // the client went away; the provider call was cancelled with it
            log.LogDebug("Client left request {RequestId}: {Error}", ProxyErrors.Format(x.RequestId), ex.GetType().Name);
            x.Outcome = Outcomes.ClientDisconnected;
            x.Status ??= http.Response.HasStarted ? http.Response.StatusCode : ClientClosedStatus;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Proxy request {RequestId} failed", ProxyErrors.Format(x.RequestId));
            x.Outcome = Outcomes.GatewayError;
            if (!http.Response.HasStarted) await ProxyErrors.WriteAsync(http, 500, ProxyErrors.ServerError, null, "Internal error in the gateway.");
            else http.Abort();
        }
        finally
        {
            x.Complete(http, s, log);
        }
    }

    private static async Task HandleAsync(HttpContext http, ProxyExchange x, ProxyServices s, ILogger log, CancellationToken ct)
    {
        var options = s.Options.Value;

        // 0. protect the gateway: a full ledger buffer means the database has been down for a while (NFR-06)
        if (s.Ledger.IsFull)
        {
            x.NotRecorded = true;
            await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, ErrorCodes.LedgerUnavailable,
                "The gateway cannot record requests at the moment. Retry with back-off.");
            return;
        }
        var address = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (s.FailedAuth.RetryAfter(address, options.FailedAuthPerMinute) is { } wait)
        {
            x.NotRecorded = true; // the flood itself: recording it would let it fill the ledger
            http.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            await ProxyErrors.WriteAsync(http, 429, ProxyErrors.RateLimit, ErrorCodes.RateLimitExceeded,
                "Too many requests with an invalid key from this address. Retry after the interval in Retry-After.", null,
                new() { ["limit"] = "failed_authentications_per_minute" });
            return;
        }

        // 1. authenticate
        var grant = await s.Keys.AuthenticateAsync(http.Request.Headers.Authorization, ct);
        if (grant is null)
        {
            s.FailedAuth.RecordFailure(address);
            x.Outcome = Outcomes.InvalidKey;
            await ProxyErrors.InvalidKey(http);
            return;
        }
        x.Grant = grant;
        var snapshot = s.Cache.Current;
        if (snapshot.Policy(grant.PolicyId) is not { } policy)
        {
            await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, null, "The policy of this key is not loaded yet. Retry in a few seconds.");
            return;
        }

        // 2. admit: size, shape, model alias, output limit, rate limits, budget (PRD section 6)
        var (raw, tooLarge) = await ReadBodyAsync(http.Request, options.MaxBodyBytes, ct);
        if (tooLarge)
        {
            x.Outcome = Outcomes.RequestTooLarge;
            await ProxyErrors.WriteAsync(http, 413, ProxyErrors.InvalidRequest, ErrorCodes.RequestTooLarge,
                $"The request body is larger than {options.MaxBodyBytes} bytes.");
            return;
        }
        JsonObject? body;
        try { body = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = MaxJsonDepth }) as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null)
        {
            x.Outcome = Outcomes.InvalidRequest;
            await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.InvalidRequest,
                $"The body must be a JSON object, nested at most {MaxJsonDepth} levels deep.");
            return;
        }
        if (body["model"] is not JsonValue modelValue || !modelValue.TryGetValue<string>(out var alias) || string.IsNullOrWhiteSpace(alias))
        {
            x.Outcome = Outcomes.InvalidRequest;
            await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.InvalidRequest, "'model' is required: a model alias such as chat-default.", "model");
            return;
        }
        x.Alias = alias;
        x.Prompt = TokenEstimate.Prompt(body["messages"]);
        if (!policy.AllowedModels.Contains(alias))
        {
            x.Outcome = Outcomes.ModelNotAllowed;
            await ProxyErrors.WriteAsync(http, 403, ProxyErrors.InvalidRequest, ErrorCodes.ModelNotAllowed,
                $"The model alias '{alias}' is not allowed for this key. Allowed: {string.Join(", ", policy.AllowedModels.Order(StringComparer.Ordinal))}.", "model");
            return;
        }
        var outputLimit = policy.MaxOutputTokens;
        foreach (var field in OutputLimitFields)
        {
            if (body[field] is null) continue;
            if (body[field] is not JsonValue v || !v.TryGetValue<long>(out var requested) || requested < 1)
            {
                x.Outcome = Outcomes.InvalidRequest;
                await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.InvalidRequest, $"'{field}' must be a positive integer.", field);
                return;
            }
            if (requested > policy.MaxOutputTokens)
            {
                x.Outcome = Outcomes.RequestTooLarge;
                await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.RequestTooLarge,
                    $"'{field}' is {requested}, above the limit of {policy.MaxOutputTokens} output tokens of this key's policy.", field,
                    new() { ["maxOutputTokens"] = policy.MaxOutputTokens });
                return;
            }
            outputLimit = Math.Min(outputLimit, (int)requested);
        }

        // rate limits count the estimate now and the reported usage at the end (FR-LM-02)
        var estimate = x.Prompt.Tokens + outputLimit;
        if (estimate > policy.TokensPerMinute)
        {
            x.Outcome = Outcomes.RequestTooLarge;
            await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.RequestTooLarge,
                $"This request needs an estimated {estimate} tokens (input plus output limit), more than the {policy.TokensPerMinute} tokens per minute of this key's policy. Send less, or ask for fewer output tokens.",
                null, new() { ["estimatedTokens"] = estimate, ["tokensPerMinute"] = policy.TokensPerMinute });
            return;
        }
        var rate = s.Limits.TryAdmit(grant.KeyId, policy, estimate);
        http.Response.Headers[RemainingRequestsHeader] = rate.RemainingRequests.ToString(CultureInfo.InvariantCulture);
        http.Response.Headers[RemainingTokensHeader] = rate.RemainingTokens.ToString(CultureInfo.InvariantCulture);
        if (!rate.Admitted)
        {
            x.Outcome = Outcomes.RateLimited;
            http.Response.Headers.RetryAfter = rate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            var (limit, message) = rate.Refusal switch
            {
                LimitRefusal.Concurrency => ("concurrent_requests", $"This key already has {policy.MaxConcurrent} requests in flight, the limit of its policy."),
                LimitRefusal.TokensPerMinute => ("tokens_per_minute", $"This key has used its {policy.TokensPerMinute} tokens for this minute."),
                _ => ("requests_per_minute", $"This key has made its {policy.RequestsPerMinute} requests for this minute."),
            };
            await ProxyErrors.WriteAsync(http, 429, ProxyErrors.RateLimit, ErrorCodes.RateLimitExceeded,
                message + " Retry after the interval in Retry-After.", null,
                new() { ["limit"] = limit, ["retryAfterSeconds"] = rate.RetryAfterSeconds });
            return;
        }
        x.Lease = rate.Lease;

        var targets = snapshot.Targets(alias);
        if (targets.Count == 0)
        {
            x.Outcome = Outcomes.ProviderUnavailable;
            await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, ErrorCodes.ProviderUnavailable, $"No provider target is configured for '{alias}'.");
            return;
        }

        // the reservation: estimated input plus the output limit, at the current price of the first target (FR-LM-07)
        var firstPrice = snapshot.PriceAt(targets[0].Provider, targets[0].Model, x.ArrivedAt);
        var amount = firstPrice is null ? 0m : Pricing.Cost(new TokenUsage(x.Prompt.Tokens, outputLimit), firstPrice);
        var budget = s.Budgets.TryReserve(grant, snapshot.BudgetsFor(grant), amount);
        switch (budget.Status)
        {
            case BudgetStatus.NotLoaded:
                await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, null, "Budget totals are not loaded yet. Retry in a few seconds.");
                return;
            case BudgetStatus.Refused:
                x.Outcome = Outcomes.BudgetExceeded;
                await BudgetExceededAsync(http, budget, x.ArrivedAt);
                return;
        }
        x.Reservation = budget.Reservation;
        if (budget.RemainingUsd is { } remaining) http.Response.Headers[BudgetRemainingHeader] = BillingPeriod.Usd(remaining, 6);

        // 3. guard: credentials and personal data are replaced in the body, then the prompt is scored for injection (PRD section 14)
        x.MarkAdmitted();
        var guard = await s.Guardrails.GuardAsync(body["messages"], policy.Guardrails, policy.StoreExcerpt, ct);
        x.MarkGuarded();
        x.Guard = guard;
        if (guard.Summary is { } summary) http.Response.Headers[GuardrailsHeader] = summary;
        if (guard.Verdict != GuardVerdict.Forward)
        {
            var details = new Dictionary<string, object?> { ["guardrail"] = guard.Guardrail };
            foreach (var (k, v) in guard.Details) details[k] = v;
            if (guard.Verdict == GuardVerdict.Blocked)
            {
                x.Outcome = Outcomes.Blocked;
                await ProxyErrors.WriteAsync(http, 400, ProxyErrors.InvalidRequest, ErrorCodes.GuardrailBlocked, guard.Message!, null, details);
            }
            else
            {
                x.Outcome = Outcomes.GuardrailUnavailable;
                await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, ErrorCodes.GuardrailUnavailable, guard.Message!, null, details);
            }
            return;
        }

        // 4. route, with fallback to the next target before the first byte (FR-RT-02)
        var stream = body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var isStream) && isStream;
        var clientWantsUsage = stream && body["stream_options"]?["include_usage"] is JsonValue u && u.TryGetValue<bool>(out var wants) && wants;
        await RouteAsync(http, x, s, body, targets, snapshot, stream, clientWantsUsage, log, ct);
    }

    /// <summary>
    /// Tries the targets in order, skipping those whose circuit is open (FR-RT-03). A target that fails before anything has
    /// been sent to the client is replaced by the next one; after the first byte the answer is never switched (PRD section 6).
    /// </summary>
    private static async Task RouteAsync(HttpContext http, ProxyExchange x, ProxyServices s, JsonObject body, IReadOnlyList<RouteTarget> targets,
        GatewaySnapshot snapshot, bool stream, bool clientWantsUsage, ILogger log, CancellationToken ct)
    {
        ForwardResult? lastFailure = null;
        var attempts = 0;
        foreach (var target in targets)
        {
            if (!s.Breaker.TryAcquire(target.Label))
            {
                log.LogInformation("Skipping {Target}: its circuit is open", target.Label);
                x.Attempts.Add(new RouteAttempt(target.Provider, target.Model, "skipped", "circuit_open", null, x.ElapsedMs(), 0));
                continue;
            }
            if (attempts++ > 0) x.FallbackCount++;
            x.Target = target;
            var started = Stopwatch.GetTimestamp();
            var startMs = x.ElapsedMs();
            x.BeginAttempt(target, startMs);
            var verdict = Verdict.Abandoned;
            ForwardResult? failure = null;
            int? attemptStatus = null;
            try
            {
                var result = await s.Forwarder.SendAsync(target, Rewrite(body, target, stream), ct);
                if (result.Call is not { } call)
                {
                    verdict = Verdict.Failed;
                    lastFailure = failure = result;
                    continue;
                }
                await using (call)
                {
                    var isEventStream = call.Response.Content.Headers.ContentType?.MediaType == "text/event-stream";
                    var served = stream && call.Response.IsSuccessStatusCode && isEventStream
                        ? await TryRelayStreamAsync(http, x, s, call, clientWantsUsage, log)
                        : await TryRelayBodyAsync(http, x, s, call, snapshot, log);
                    if (!served)
                    {
                        verdict = Verdict.Failed;
                        lastFailure = failure = ForwardResult.Failed(call.TimedOut ? UpstreamFailure.Timeout : UpstreamFailure.Unreachable);
                        attemptStatus = (int)call.Response.StatusCode;
                        continue;
                    }
                    verdict = x.Outcome == Outcomes.ProviderError && x.Billable ? Verdict.Failed // a stream that broke midway
                        : x.Outcome == Outcomes.ClientDisconnected ? Verdict.Abandoned
                        : Verdict.Succeeded;
                    return;
                }
            }
            finally
            {
                var elapsed = Stopwatch.GetElapsedTime(started);
                x.UpstreamTicks += elapsed.Ticks;
                x.EndAttempt(new RouteAttempt(target.Provider, target.Model,
                    verdict switch { Verdict.Succeeded => "served", Verdict.Failed => "failed", _ => "abandoned" },
                    verdict == Verdict.Failed ? AttemptReason(failure, x.Outcome) : null,
                    failure?.ProviderStatus ?? attemptStatus, startMs, (int)elapsed.TotalMilliseconds));
                switch (verdict)
                {
                    case Verdict.Succeeded: s.Breaker.RecordSuccess(target.Label); break;
                    case Verdict.Failed: s.Breaker.RecordFailure(target.Label); break;
                    default: s.Breaker.RecordAbandoned(target.Label); break;
                }
            }
        }

        x.Outcome = Outcomes.ProviderUnavailable;
        if (attempts == 0)
            await ProxyErrors.WriteAsync(http, 503, ProxyErrors.ServerError, ErrorCodes.ProviderUnavailable,
                $"Every provider target of '{x.Alias}' is failing and paused by its circuit breaker. Retry with back-off.", null,
                new() { ["reason"] = "circuit_open", ["providerStatus"] = null });
        else
            await ProxyErrors.ProviderUnavailable(http, x.Alias!, lastFailure ?? ForwardResult.Failed(UpstreamFailure.Unreachable));
    }

    private enum Verdict { Abandoned, Succeeded, Failed }

    /// <summary>Why a target was left: the forwarder's failure, or a stream that broke after the provider accepted it.</summary>
    private static string AttemptReason(ForwardResult? failure, string outcome) => failure?.Failure switch
    {
        UpstreamFailure.NotConfigured => "not_configured",
        UpstreamFailure.Unreachable => "unreachable",
        UpstreamFailure.Timeout => "timeout",
        UpstreamFailure.ServerError => "server_error",
        UpstreamFailure.RateLimited => "rate_limited",
        _ => outcome == Outcomes.ProviderError ? "stream_broken" : "failed",
    };

    private static async Task ModelsAsync(HttpContext http, KeyAuthenticator keys, PolicyCache cache)
    {
        ProxyErrors.Begin(http);
        var grant = await keys.AuthenticateAsync(http.Request.Headers.Authorization, http.RequestAborted);
        if (grant is null) { await ProxyErrors.InvalidKey(http); return; }
        var snapshot = cache.Current;
        var aliases = snapshot.Policy(grant.PolicyId)?.AllowedModels.Where(a => snapshot.Targets(a).Count > 0).Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>();
        var created = snapshot.LoadedAt.ToUnixTimeSeconds();
        await http.Response.WriteAsJsonAsync(new
        {
            @object = "list",
            data = aliases.Select(a => new { id = a, @object = "model", created, owned_by = "tollgate" }),
        }, http.RequestAborted);
    }

    /// <summary>
    /// The body the provider receives: the client's body with the alias replaced by the target's model name, and usage
    /// requested for streams. Every other field passes unchanged (ADR-03, FR-PX-03).
    /// </summary>
    internal static byte[] Rewrite(JsonObject body, RouteTarget target, bool stream)
    {
        body["model"] = target.Model;
        if (stream)
        {
            if (body["stream_options"] is JsonObject options) options["include_usage"] = true;
            else body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        return JsonSerializer.SerializeToUtf8Bytes(body, Json.Relaxed);
    }

    /// <summary>402 with the budget, the spend and the reset time (US-03, ADR-05). Clients must not retry it.</summary>
    private static Task BudgetExceededAsync(HttpContext http, BudgetDecision decision, DateTimeOffset now)
    {
        var budget = decision.Refusing!;
        var scope = budget.Scope == BudgetScope.Team ? "team" : "application";
        var limit = BillingPeriod.Usd(budget.LimitUsd, 2);
        return ProxyErrors.WriteAsync(http, 402, ProxyErrors.InsufficientQuota, ErrorCodes.BudgetExceeded,
            $"The monthly budget of {limit} USD for {scope} {budget.ScopeName} is spent.", null,
            new()
            {
                ["scope"] = scope,
                ["limitUsd"] = limit,
                ["spentUsd"] = BillingPeriod.Usd(decision.SpentUsd, 6),
                ["resetsAt"] = BillingPeriod.NextStart(now).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            });
    }

    /// <summary>A whole response. False when the body could not be read: nothing has been sent, so the next target may answer.</summary>
    private static async Task<bool> TryRelayBodyAsync(HttpContext http, ProxyExchange x, ProxyServices s, UpstreamCall call, GatewaySnapshot snapshot, ILogger log)
    {
        byte[] bytes;
        try
        {
            call.ArmRemaining();
            bytes = await call.Response.Content.ReadAsByteArrayAsync(call.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException && !http.RequestAborted.IsCancellationRequested)
        {
            return false;
        }

        var status = (int)call.Response.StatusCode;
        if (call.Response.IsSuccessStatusCode)
        {
            x.Billable = true;
            x.Outcome = Outcomes.Completed;
            x.Usage = Usage.FromBody(bytes);
            if (x.Usage is null) x.OutputChars = Usage.ContentCharsOfBody(bytes);
            if (x.FinalUsage() is { } usage) http.Response.Headers[CostHeader] = Pricing.Format(x.CostOf(usage, snapshot));
            // the client gets its own values back in place of the placeholders (FR-GR-04)
            if (x.Guard?.Map is { HasRestorable: true } map) bytes = ResponseRestorer.Restore(bytes, map) ?? bytes;
        }
        else
        {
            // a provider's own rejection of the request (4xx) goes to the client as sent (PRD section 6)
            x.Outcome = Outcomes.ProviderError;
        }
        http.Response.Headers[ServedByHeader] = call.Target.Label;
        http.Response.StatusCode = status;
        http.Response.ContentType = call.Response.Content.Headers.ContentType?.ToString() ?? "application/json";
        http.Response.ContentLength = bytes.Length;
        x.MarkFirstByte();
        x.Complete(http, s, log);
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
        return true;
    }

    /// <summary>
    /// Passes each event on as it arrives (FR-PX-02). Nothing is sent to the client before the first event, so a target that
    /// fails before it returns false and the next target is tried.
    /// </summary>
    private static async Task<bool> TryRelayStreamAsync(HttpContext http, ProxyExchange x, ProxyServices s, UpstreamCall call, bool clientWantsUsage, ILogger log)
    {
        SseReader reader;
        List<string>? next;
        try
        {
            reader = new SseReader(await call.Response.Content.ReadAsStreamAsync(call.Token));
            next = await reader.ReadEventAsync(call.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException && !http.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("Target {Target} failed before its first event: {Error}", call.Target.Label, ex.GetType().Name);
            return false;
        }
        if (next is null) return false;

        x.Billable = true;
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        http.Response.Headers[ServedByHeader] = call.Target.Label;
        http.Response.StatusCode = 200;
        http.Response.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        var done = false;
        var restorer = x.Guard?.Map is { HasRestorable: true } map ? new StreamRestorer(map) : null; // FR-GR-05
        try
        {
            while (next is not null)
            {
                var rewritten = StreamRewriter.Rewrite(next, clientWantsUsage);
                if (restorer is not null && rewritten.Text is { } raw) rewritten = rewritten with { Text = restorer.Process(raw) };
                x.OutputChars += rewritten.ContentChars;
                if (rewritten.Usage is { } usage) x.Usage = usage;
                if (rewritten.IsDone)
                {
                    x.Outcome = Outcomes.Completed;
                    x.Complete(http, s, log); // before [DONE] reaches the client
                }
                if (rewritten.Text is { } text)
                {
                    x.MarkFirstByte();
                    await http.Response.WriteAsync(text, http.RequestAborted);
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                }
                if (rewritten.IsDone) { done = true; break; }
                call.ArmIdle();
                next = await reader.ReadEventAsync(call.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
        {
            if (http.RequestAborted.IsCancellationRequested)
            {
                // the client closed the stream: the provider call is cancelled; tokens so far are counted as an estimate
                x.Outcome = Outcomes.ClientDisconnected;
                return true;
            }
            log.LogWarning("Stream from {Target} failed midway: {Error}", call.Target.Label, ex.GetType().Name);
        }
        if (done)
        {
            x.Outcome = Outcomes.Completed;
            return true;
        }
        // a stream is never restarted after its first byte (PRD section 6). An incomplete one is cut, so the client sees
        // an error instead of a short answer that looks complete (D-14).
        x.Outcome = Outcomes.ProviderError;
        if (!http.RequestAborted.IsCancellationRequested) http.Abort();
        return true;
    }

    private static async Task<(byte[] Body, bool TooLarge)> ReadBodyAsync(HttpRequest request, long max, CancellationToken ct)
    {
        if (request.ContentLength > max) return ([], true);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > max) return ([], true);
                buffer.Write(chunk, 0, read);
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ([], true);
        }
        return (buffer.ToArray(), false);
    }
}
