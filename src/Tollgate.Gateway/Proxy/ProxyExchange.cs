using System.Diagnostics;
using Tollgate.Accounting;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Guardrails;

namespace Tollgate.Gateway.Proxy;

/// <summary>
/// What the gateway learns about one proxy request on its way through the four stages, and the accounting at its end:
/// release of the rate-limit lease, settlement of the budget reservation, and the ledger row (FR-AC-01). Every request
/// that reaches the handler is recorded, rejected ones included, except those refused before authentication to protect
/// the gateway itself (a full ledger buffer, an address over the failed-authentication limit).
/// </summary>
internal sealed class ProxyExchange(Guid requestId, DateTimeOffset arrivedAt)
{
    private const int MaxAliasLength = 100;
    private readonly long _started = Stopwatch.GetTimestamp();
    private int _completed;

    public Guid RequestId { get; } = requestId;
    public DateTimeOffset ArrivedAt { get; } = arrivedAt;
    public KeyGrant? Grant { get; set; }
    public string? Alias { get; set; }
    /// <summary>The target that answered, or the last one tried.</summary>
    public RouteTarget? Target { get; set; }
    public string Outcome { get; set; } = Outcomes.GatewayError;
    /// <summary>The status recorded when it differs from the response (a client that left gets 499).</summary>
    public int? Status { get; set; }
    public PromptFacts Prompt { get; set; }
    public TokenUsage? Usage { get; set; }
    /// <summary>The provider accepted the request (2xx), so it may bill for it even if no usage was reported.</summary>
    public bool Billable { get; set; }
    public int OutputChars { get; set; }
    public long UpstreamTicks { get; set; }
    public int? TtfbMs { get; private set; }
    public int FallbackCount { get; set; }
    public RateLease? Lease { get; set; }
    public BudgetReservation? Reservation { get; set; }
    /// <summary>Refused before authentication to protect the gateway: no ledger row.</summary>
    public bool NotRecorded { get; set; }
    public bool UsageEstimated { get; private set; }
    /// <summary>The result of the guard stage: events to record, and the placeholder map for restoring the answer.</summary>
    public GuardResult? Guard { get; set; }
    public int? AdmitMs { get; private set; }
    public int? GuardMs { get; private set; }
    /// <summary>Each target tried or skipped, in order (the request view shows why the gateway left each one).</summary>
    public List<RouteAttempt> Attempts { get; } = [];

    private (RouteTarget Target, int StartMs)? _inFlight;

    /// <summary>The target being tried now; its attempt is written by <see cref="EndAttempt"/> or, if the ledger row is queued first, by <see cref="Complete"/>.</summary>
    public void BeginAttempt(RouteTarget target, int startMs) => _inFlight = (target, startMs);

    /// <summary>Records the attempt in flight, unless <see cref="Complete"/> already did, with the outcome it knew then.</summary>
    public void EndAttempt(RouteAttempt attempt)
    {
        if (_inFlight is null) return;
        _inFlight = null;
        Attempts.Add(attempt);
    }

    public void MarkAdmitted() => AdmitMs ??= ElapsedMs();
    public void MarkGuarded() => GuardMs ??= ElapsedMs() - (AdmitMs ?? 0);

    public void MarkFirstByte() => TtfbMs ??= ElapsedMs();

    public int ElapsedMs() => (int)Stopwatch.GetElapsedTime(_started).TotalMilliseconds;

    /// <summary>
    /// The usage to account: as reported by the provider, or estimated when an accepted answer came without it (a stream that
    /// broke or that the client left, FR-AC-02). Provider-reported usage always wins over the estimate.
    /// </summary>
    public TokenUsage? FinalUsage()
    {
        if (Usage is { } reported) return reported;
        if (!Billable) return null;
        UsageEstimated = true;
        return new TokenUsage(Prompt.Tokens, TokenEstimate.OfOutput(OutputChars));
    }

    /// <summary>Tokens times the price in force for the target at the time of the request (FR-AC-03).</summary>
    public decimal CostOf(TokenUsage usage, GatewaySnapshot snapshot) =>
        Target is { } t && snapshot.PriceAt(t.Provider, t.Model, ArrivedAt) is { } price ? Pricing.Cost(usage, price) : 0m;

    /// <summary>
    /// Releases the lease and the reservation, records budget warnings, and queues the ledger row. Called once the outcome
    /// is known, just before the last bytes go to the client, so a client that sends its next request at once finds its
    /// limits and budget already settled; and again, without effect, when the handler ends.
    /// </summary>
    public void Complete(HttpContext http, ProxyServices s, ILogger log)
    {
        if (NotRecorded || Interlocked.Exchange(ref _completed, 1) == 1) return;
        if (_inFlight is { } f) // the row is queued before the last bytes go out, so the serving attempt is still open
        {
            var (result, reason) = Outcome == Outcomes.ProviderError && Billable ? ("failed", "stream_broken")
                : Outcome == Outcomes.ClientDisconnected ? ("abandoned", (string?)null)
                : ("served", null);
            var attemptMs = ElapsedMs() - f.StartMs;
            Attempts.Add(new RouteAttempt(f.Target.Provider, f.Target.Model, result, reason, null, f.StartMs, attemptMs));
            UpstreamTicks += TimeSpan.FromMilliseconds(attemptMs).Ticks; // its provider time, which the caller adds only afterwards
            _inFlight = null;
        }
        var (cache, budgets, ledger) = (s.Cache, s.Budgets, s.Ledger);
        var snapshot = cache.Current;
        var usage = FinalUsage();
        var cost = usage is { } u ? CostOf(u, snapshot) : 0m;

        Lease?.Complete(usage?.TotalTokens ?? 0);
        if (Reservation is { } reservation && Grant is { } grant)
        {
            foreach (var warning in budgets.Settle(reservation, cost, snapshot.BudgetsFor(grant)))
            {
                log.LogWarning("Budget {Budget} of {Scope} {Name} reached {Pct}%", warning.Budget.Id, warning.Budget.Scope, warning.Budget.ScopeName, warning.Pct);
                ledger.TryEnqueue(BudgetWarningEvent(warning, Clock(http)));
            }
        }

        if (Guard is { } guard)
            foreach (var e in guard.Events)
                ledger.TryEnqueue(new GuardrailEvent
                {
                    CreatedAt = ArrivedAt,
                    RequestId = RequestId,
                    TeamId = Grant?.TeamId,
                    ApplicationId = Grant?.ApplicationId,
                    Guardrail = e.Guardrail,
                    Action = e.Action,
                    Mode = e.Mode,
                    Score = e.Score,
                    Threshold = e.Threshold,
                    Details = e.Details,
                });

        ledger.TryEnqueue(new RequestRecord
        {
            Id = RequestId,
            CreatedAt = ArrivedAt,
            TeamId = Grant?.TeamId,
            ApplicationId = Grant?.ApplicationId,
            VirtualKeyId = Grant?.KeyId,
            ModelAlias = Alias is { Length: > MaxAliasLength } a ? a[..MaxAliasLength] : Alias,
            Provider = Target?.Provider,
            Model = Target?.Model,
            Outcome = Outcome,
            HttpStatus = Status ?? http.Response.StatusCode,
            InputTokens = usage?.PromptTokens ?? 0,
            OutputTokens = usage?.CompletionTokens ?? 0,
            UsageEstimated = UsageEstimated,
            CostUsd = cost,
            LatencyMs = ElapsedMs(),
            UpstreamMs = Target is null ? null : (int)TimeSpan.FromTicks(UpstreamTicks).TotalMilliseconds,
            TtfbMs = TtfbMs,
            FallbackCount = FallbackCount,
            AdmitMs = AdmitMs,
            GuardMs = GuardMs,
            Attempts = Attempts.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(Attempts, AttemptJson),
            PromptHash = Prompt.Sha256,
            PromptChars = Prompt.Chars,
            Excerpt = Guard?.Excerpt,
            TraceId = Activity.Current?.TraceId.ToHexString(),
        });
    }

    private static readonly System.Text.Json.JsonSerializerOptions AttemptJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static DateTimeOffset Clock(HttpContext http) => http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();

    private static AuditEvent BudgetWarningEvent(BudgetWarning w, DateTimeOffset now) => new()
    {
        CreatedAt = now,
        ActorLabel = "system",
        Action = AuditActions.BudgetWarning,
        TargetType = "budget",
        TargetId = w.Budget.Id,
        TargetLabel = $"{(w.Budget.Scope == BudgetScope.Team ? "team" : "application")} {w.Budget.ScopeName}",
        After = System.Text.Json.JsonSerializer.Serialize(new
        {
            thresholdPct = w.Pct,
            spentUsd = BillingPeriod.Usd(w.SpentUsd, 6),
            limitUsd = BillingPeriod.Usd(w.Budget.LimitUsd, 2),
            mode = w.Budget.IsHard ? "hard" : "soft",
            period = w.PeriodStart.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
        }),
    };
}

/// <summary>
/// One provider target of a request: served, failed (with the reason), skipped because its circuit was open, or abandoned
/// because the client left. Times are milliseconds from the arrival of the request.
/// </summary>
internal sealed record RouteAttempt(string Provider, string Model, string Result, string? Reason, int? ProviderStatus, int StartMs, int Ms);
