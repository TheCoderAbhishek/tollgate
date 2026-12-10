using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tollgate.Accounting;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Routing;

namespace Tollgate.UnitTests;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>FR-LM-01 to FR-LM-03: requests and tokens per minute, and requests in flight, per key.</summary>
public class KeyRateLimiterTests
{
    private static readonly PolicyLimits Policy = new(Guid.NewGuid(), "p", new HashSet<string>(), RequestsPerMinute: 3, TokensPerMinute: 100, MaxConcurrent: 2, MaxOutputTokens: 50);
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 10, TimeSpan.Zero));

    [Fact]
    public void Requests_per_minute_are_counted_per_key_and_reset_with_the_minute()
    {
        var limiter = new KeyRateLimiter(_clock);
        var key = Guid.NewGuid();
        for (var i = 0; i < 3; i++) limiter.TryAdmit(key, Policy, 1).Lease!.Complete(1);

        var refused = limiter.TryAdmit(key, Policy, 1);
        Assert.Equal(LimitRefusal.RequestsPerMinute, refused.Refusal);
        Assert.Equal(50, refused.RetryAfterSeconds); // 10:00:10 → the window ends at 10:01:00
        Assert.Equal(0, refused.RemainingRequests);
        Assert.True(limiter.TryAdmit(Guid.NewGuid(), Policy, 1).Admitted); // another key is unaffected

        _clock.Advance(TimeSpan.FromSeconds(50));
        var next = limiter.TryAdmit(key, Policy, 1);
        Assert.True(next.Admitted);
        Assert.Equal(2, next.RemainingRequests);
    }

    [Fact]
    public void Tokens_count_the_estimate_and_are_corrected_with_the_reported_usage()
    {
        var limiter = new KeyRateLimiter(_clock);
        var key = Guid.NewGuid();
        var first = limiter.TryAdmit(key, Policy, 60);
        Assert.Equal(40, first.RemainingTokens);
        Assert.Equal(LimitRefusal.TokensPerMinute, limiter.TryAdmit(key, Policy, 60).Refusal); // 60 + 60 > 100

        first.Lease!.Complete(actualTokens: 20); // the provider reported 20: 40 tokens come back
        var second = limiter.TryAdmit(key, Policy, 60);
        Assert.True(second.Admitted);
        Assert.Equal(20, second.RemainingTokens);
    }

    [Fact]
    public void Concurrency_is_released_when_the_response_ends()
    {
        var limiter = new KeyRateLimiter(_clock);
        var key = Guid.NewGuid();
        var policy = Policy with { RequestsPerMinute = 100 };
        var a = limiter.TryAdmit(key, policy, 1);
        limiter.TryAdmit(key, policy, 1);
        var refused = limiter.TryAdmit(key, policy, 1);
        Assert.Equal(LimitRefusal.Concurrency, refused.Refusal);
        Assert.Equal(1, refused.RetryAfterSeconds);

        a.Lease!.Complete(1);
        a.Lease.Complete(1); // a second release is ignored
        Assert.True(limiter.TryAdmit(key, policy, 1).Admitted);
        Assert.Equal(LimitRefusal.Concurrency, limiter.TryAdmit(key, policy, 1).Refusal);
    }

    [Fact]
    public void Failed_authentications_are_limited_per_address()
    {
        var limiter = new FailedAuthLimiter(_clock);
        for (var i = 0; i < 3; i++) limiter.RecordFailure("10.0.0.1");
        Assert.Equal(50, limiter.RetryAfter("10.0.0.1", limit: 3));
        Assert.Null(limiter.RetryAfter("10.0.0.2", limit: 3));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(limiter.RetryAfter("10.0.0.1", limit: 3));
    }
}

/// <summary>FR-LM-04 to FR-LM-07: monthly budgets with reservations, hard and soft, and warnings.</summary>
public class BudgetTrackerTests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
    private static readonly KeyGrant Grant = new(Guid.NewGuid(), "tg_live_abcd", Guid.NewGuid(), "support-bot", Guid.NewGuid(), Guid.NewGuid(), null);

    private BudgetTracker Loaded(decimal teamSpent = 0, decimal appSpent = 0, params (Guid, int)[] warned)
    {
        var tracker = new BudgetTracker(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<BudgetTracker>.Instance);
        tracker.Load(new SpendTotals(new Dictionary<Guid, decimal> { [Grant.TeamId] = teamSpent }, new Dictionary<Guid, decimal> { [Grant.ApplicationId] = appSpent },
            warned.ToHashSet()), BillingPeriod.StartOf(_clock.GetUtcNow()));
        return tracker;
    }

    private static BudgetView App(decimal limit, bool hard = true, int warnAt = 80) => new(Guid.NewGuid(), BudgetScope.Application, Grant.ApplicationId, "support-bot", limit, hard, warnAt);
    private static BudgetView Team(decimal limit, bool hard = true) => new(Guid.NewGuid(), BudgetScope.Team, Grant.TeamId, "Support", limit, hard, 80);

    [Fact]
    public void A_hard_budget_refuses_when_spend_plus_reservations_would_exceed_it()
    {
        var tracker = Loaded(appSpent: 9.90m);
        var budgets = new[] { App(10m) };
        var first = tracker.TryReserve(Grant, budgets, 0.06m);
        Assert.Equal(BudgetStatus.Admitted, first.Status);
        Assert.Equal(0.04m, first.RemainingUsd);

        // 9.90 spent + 0.06 reserved in flight + 0.06 > 10: the second concurrent request is refused
        var second = tracker.TryReserve(Grant, budgets, 0.06m);
        Assert.Equal(BudgetStatus.Refused, second.Status);
        Assert.Equal(9.90m, second.SpentUsd);
        Assert.Same(budgets[0], second.Refusing);

        // the first one cost less than reserved: the difference comes back
        tracker.Settle(first.Reservation!, 0.02m, budgets);
        Assert.Equal((9.92m, 0m), tracker.Current(BudgetScope.Application, Grant.ApplicationId));
        Assert.Equal(BudgetStatus.Admitted, tracker.TryReserve(Grant, budgets, 0.06m).Status);
    }

    [Fact]
    public void A_failed_request_releases_its_reservation()
    {
        var tracker = Loaded();
        var budgets = new[] { App(1m) };
        var r = tracker.TryReserve(Grant, budgets, 0.5m).Reservation!;
        Assert.Equal((0m, 0.5m), tracker.Current(BudgetScope.Application, Grant.ApplicationId));
        tracker.Settle(r, 0m, budgets);
        tracker.Settle(r, 0.5m, budgets); // settling twice changes nothing
        Assert.Equal((0m, 0m), tracker.Current(BudgetScope.Application, Grant.ApplicationId));
    }

    [Fact]
    public void The_team_budget_applies_to_every_application_of_the_team()
    {
        var tracker = Loaded(teamSpent: 4.99m);
        var refused = tracker.TryReserve(Grant, [Team(5m), App(100m)], 0.02m);
        Assert.Equal(BudgetStatus.Refused, refused.Status);
        Assert.Equal(BudgetScope.Team, refused.Refusing!.Scope);
    }

    [Fact]
    public void A_soft_budget_admits_past_its_limit_and_records_warnings_once()
    {
        var tracker = Loaded(appSpent: 0.70m);
        var soft = App(1m, hard: false);
        var budgets = new[] { soft };

        var a = tracker.TryReserve(Grant, budgets, 0.5m);
        Assert.Equal(BudgetStatus.Admitted, a.Status);
        var warnings = tracker.Settle(a.Reservation!, 0.15m, budgets); // 0.85: 80% crossed
        Assert.Equal(new[] { 80 }, warnings.Select(w => w.Pct));

        var b = tracker.TryReserve(Grant, budgets, 0.5m);
        Assert.Equal(BudgetStatus.Admitted, b.Status);
        Assert.Equal(new[] { 100 }, tracker.Settle(b.Reservation!, 0.5m, budgets).Select(w => w.Pct)); // 1.35: past the limit, still admitted

        var c = tracker.TryReserve(Grant, budgets, 0.5m);
        Assert.Equal(BudgetStatus.Admitted, c.Status);
        Assert.Empty(tracker.Settle(c.Reservation!, 0.5m, budgets)); // each threshold once a month
    }

    [Fact]
    public void Warnings_already_recorded_this_month_are_not_repeated_after_a_restart()
    {
        var budget = App(1m);
        var tracker = Loaded(appSpent: 0.90m, warned: (budget.Id, 80));
        var r = tracker.TryReserve(Grant, [budget], 0.01m).Reservation!;
        Assert.Empty(tracker.Settle(r, 0.01m, [budget]));
    }

    [Fact]
    public void Totals_start_from_zero_in_a_new_month()
    {
        var tracker = Loaded(appSpent: 10m);
        var budgets = new[] { App(10m) };
        Assert.Equal(BudgetStatus.Refused, tracker.TryReserve(Grant, budgets, 0.01m).Status);
        _clock.Now = new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero);
        Assert.Equal(BudgetStatus.Admitted, tracker.TryReserve(Grant, budgets, 0.01m).Status);
    }

    [Fact]
    public void Hard_budgets_are_not_enforced_before_the_totals_are_loaded()
    {
        var tracker = new BudgetTracker(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<BudgetTracker>.Instance);
        Assert.Equal(BudgetStatus.NotLoaded, tracker.TryReserve(Grant, [App(10m)], 0.01m).Status);
        Assert.Equal(BudgetStatus.Admitted, tracker.TryReserve(Grant, [App(10m, hard: false)], 0.01m).Status);
    }

    [Fact]
    public void The_reservation_is_estimated_input_plus_output_limit_at_the_first_target_price()
    {
        // FR-LM-07 with the PRD example: 58 input tokens and an output limit of 300 at 0.15 and 0.60 per million
        var price = new ModelPriceView("provider-b", "small-chat-v1", 0.15m, 0.60m, DateTimeOffset.MinValue);
        Assert.Equal(0.000189m, Pricing.Cost(new TokenUsage(58, 300), price));
    }
}

public class TokenEstimateTests
{
    [Fact]
    public void The_estimate_follows_the_rule_of_the_simulated_provider()
    {
        var messages = JsonNode.Parse("""[{"role":"system","content":"Be brief."},{"role":"user","content":[{"type":"text","text":"Hello there"}]},{"role":"user","content":""}]""");
        var facts = TokenEstimate.Prompt(messages);
        Assert.Equal(FakeProvider.Tokens.Count("Be brief.") + FakeProvider.Tokens.Count("Hello there") + 1, facts.Tokens);
        Assert.Equal(20, facts.Chars);
        Assert.Matches("^[0-9a-f]{64}$", facts.Sha256);
        Assert.Equal(facts.Sha256, TokenEstimate.Prompt(JsonNode.Parse(messages!.ToJsonString())).Sha256);
        Assert.Equal(0, TokenEstimate.OfOutput(0));
        Assert.Equal(2, TokenEstimate.OfOutput(5));
    }

    [Fact]
    public void The_stream_rewriter_counts_answer_characters()
    {
        var e = StreamRewriter.Rewrite(["""data: {"choices":[{"index":0,"delta":{"content":"Hello"}}]}"""], clientWantsUsage: false);
        Assert.Equal(5, e.ContentChars);
    }
}

/// <summary>FR-RT-03 and PRD section 12: skip a target for 30 s when at least half of 10 or more calls within 30 s failed.</summary>
public class CircuitBreakerTests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
    private CircuitBreaker Breaker() => new(Options.Create(new CircuitBreakerOptions()), _clock, NullLogger<CircuitBreaker>.Instance);

    [Fact]
    public void Opens_when_half_of_ten_calls_failed_and_skips_the_target_for_30_seconds()
    {
        var breaker = Breaker();
        for (var i = 0; i < 5; i++) breaker.RecordSuccess("p/m");
        for (var i = 0; i < 4; i++) breaker.RecordFailure("p/m");
        Assert.True(breaker.TryAcquire("p/m")); // 9 calls: not enough to judge
        breaker.RecordFailure("p/m");           // 5 of 10 failed
        Assert.Equal(CircuitState.Open, breaker.StateOf("p/m"));
        Assert.False(breaker.TryAcquire("p/m"));
        Assert.True(breaker.TryAcquire("p/other"));

        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(breaker.TryAcquire("p/m"));  // the trial call
        Assert.False(breaker.TryAcquire("p/m")); // one trial at a time
        breaker.RecordSuccess("p/m");
        Assert.Equal(CircuitState.Closed, breaker.StateOf("p/m"));
    }

    [Fact]
    public void A_failed_trial_opens_the_circuit_again_and_an_abandoned_one_is_given_back()
    {
        var breaker = Breaker();
        for (var i = 0; i < 10; i++) breaker.RecordFailure("p/m");
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(breaker.TryAcquire("p/m"));
        breaker.RecordAbandoned("p/m");
        Assert.True(breaker.TryAcquire("p/m"));
        breaker.RecordFailure("p/m");
        Assert.Equal(CircuitState.Open, breaker.StateOf("p/m"));
        Assert.False(breaker.TryAcquire("p/m"));
    }

    [Fact]
    public void Old_calls_leave_the_window()
    {
        var breaker = Breaker();
        for (var i = 0; i < 9; i++) breaker.RecordFailure("p/m");
        _clock.Advance(TimeSpan.FromSeconds(31));
        for (var i = 0; i < 9; i++) breaker.RecordSuccess("p/m");
        breaker.RecordFailure("p/m"); // 1 of 10 in the window
        Assert.Equal(CircuitState.Closed, breaker.StateOf("p/m"));
    }
}

/// <summary>The ledger writer of ADR-06: bounded buffer, batches of 100 or every flush interval, retries, flush at shutdown.</summary>
public class LedgerWriterTests
{
    private sealed class FakeSink : ILedgerSink
    {
        public readonly List<LedgerBatch> Batches = [];
        public int FailuresLeft;
        public TaskCompletionSource? Gate;

        public async Task WriteAsync(LedgerBatch batch, CancellationToken ct)
        {
            if (Gate is { } gate) await gate.Task;
            lock (Batches)
            {
                if (FailuresLeft > 0) { FailuresLeft--; throw new InvalidOperationException("database down"); }
                Batches.Add(batch);
            }
        }

        public int Rows { get { lock (Batches) return Batches.Sum(b => b.Requests.Count + b.Events.Count); } }
    }

    private static (LedgerWriter Writer, FakeSink Sink) Create(LedgerOptions options)
    {
        var sink = new FakeSink();
        var services = new ServiceCollection().AddSingleton<ILedgerSink>(sink).BuildServiceProvider();
        return (new LedgerWriter(Options.Create(options), services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<LedgerWriter>.Instance), sink);
    }

    private static RequestRecord Row(Guid? key = null) => new() { Outcome = Outcomes.Completed, CreatedAt = DateTimeOffset.UtcNow, VirtualKeyId = key };

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task Writes_full_batches_at_once_and_the_rest_after_the_interval()
    {
        var (writer, sink) = Create(new LedgerOptions { FlushMs = 300, BatchSize = 100 });
        await writer.StartAsync(default);
        for (var i = 0; i < 250; i++) Assert.True(writer.TryEnqueue(Row()));
        await Eventually(() => sink.Rows == 250);
        Assert.Equal(new[] { 100, 100, 50 }, sink.Batches.Select(b => b.Requests.Count));
        await writer.StopAsync(default);
    }

    [Fact]
    public async Task Retries_a_failed_batch_without_losing_or_doubling_rows()
    {
        var (writer, sink) = Create(new LedgerOptions { FlushMs = 20 });
        sink.FailuresLeft = 2;
        await writer.StartAsync(default);
        for (var i = 0; i < 10; i++) writer.TryEnqueue(Row());
        writer.TryEnqueue(new AuditEvent { ActorLabel = "system", Action = AuditActions.BudgetWarning });
        await Eventually(() => sink.Rows == 11);
        await writer.StopAsync(default);
        Assert.Equal(11, sink.Rows);
    }

    [Fact]
    public async Task Refuses_rows_when_the_buffer_is_full_and_drains_at_shutdown()
    {
        var (writer, sink) = Create(new LedgerOptions { FlushMs = 20, BufferSize = 5, BatchSize = 2 });
        sink.Gate = new TaskCompletionSource();
        await writer.StartAsync(default);
        var accepted = 0;
        for (var i = 0; i < 20; i++) if (writer.TryEnqueue(Row())) accepted++;
        Assert.True(writer.IsFull || accepted < 20);
        Assert.True(accepted < 20);

        // the loop runs on its own thread: let it take its first batch, so shutdown is what drains the rest
        await Eventually(() => writer.Depth < accepted);
        sink.Gate.SetResult();
        await writer.StopAsync(default);
        Assert.Equal(accepted, sink.Rows);
        Assert.False(writer.TryEnqueue(Row())); // closed after shutdown
    }

    [Fact]
    public async Task Marks_a_key_as_used_at_most_once_a_minute()
    {
        var (writer, sink) = Create(new LedgerOptions { FlushMs = 20 });
        var key = Guid.NewGuid();
        await writer.StartAsync(default);
        writer.TryEnqueue(Row(key));
        await Eventually(() => sink.Rows == 1);
        writer.TryEnqueue(Row(key));
        await Eventually(() => sink.Rows == 2);
        await writer.StopAsync(default);
        Assert.Equal(new[] { 1, 0 }, sink.Batches.Select(b => b.KeysUsed.Count));
    }
}
