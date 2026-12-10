using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tollgate.Routing;

/// <summary>The circuit breaker of PRD section 12: skip a target for 30 s when at least half of 10 or more calls within 30 s failed.</summary>
public sealed class CircuitBreakerOptions
{
    public const string Section = "Routing:CircuitBreaker";
    public double FailureRatio { get; set; } = 0.5;
    public int MinimumCalls { get; set; } = 10;
    public int WindowSeconds { get; set; } = 30;
    public int OpenSeconds { get; set; } = 30;
}

public enum CircuitState { Closed, Open, HalfOpen }

/// <summary>
/// One circuit per target (provider and model, FR-RT-03). Closed: calls are counted in a sliding window. Open: the target
/// is skipped. After the open period one trial call is let through (half-open): success closes the circuit, failure opens
/// it again. A provider's 4xx counts as a success, because the target answered; a client that disconnects counts as neither.
/// </summary>
public sealed class CircuitBreaker(IOptions<CircuitBreakerOptions> options, TimeProvider clock, ILogger<CircuitBreaker> logger)
{
    private readonly ConcurrentDictionary<string, Circuit> _circuits = new(StringComparer.Ordinal);

    /// <summary>May this target be called now? In half-open state only the first caller gets the trial.</summary>
    public bool TryAcquire(string target)
    {
        var circuit = _circuits.GetOrAdd(target, _ => new Circuit());
        var now = clock.GetUtcNow();
        lock (circuit)
        {
            switch (circuit.State)
            {
                case CircuitState.Closed:
                    return true;
                case CircuitState.Open when now < circuit.OpenUntil:
                    return false;
                case CircuitState.Open:
                    circuit.State = CircuitState.HalfOpen;
                    circuit.TrialInFlight = true;
                    logger.LogInformation("Circuit of {Target} is half-open: one trial call", target);
                    return true;
                default: // half-open
                    if (circuit.TrialInFlight) return false;
                    circuit.TrialInFlight = true;
                    return true;
            }
        }
    }

    public void RecordSuccess(string target) => Record(target, success: true);

    public void RecordFailure(string target) => Record(target, success: false);

    /// <summary>The call ended without a verdict (the client disconnected): a half-open trial is given back.</summary>
    public void RecordAbandoned(string target)
    {
        if (!_circuits.TryGetValue(target, out var circuit)) return;
        lock (circuit) circuit.TrialInFlight = false;
    }

    public CircuitState StateOf(string target) => _circuits.TryGetValue(target, out var c) ? c.State : CircuitState.Closed;

    /// <summary>Every target with a circuit that is not closed, for metrics and the console.</summary>
    public IReadOnlyDictionary<string, CircuitState> NotClosed() =>
        _circuits.Where(c => c.Value.State != CircuitState.Closed).ToDictionary(c => c.Key, c => c.Value.State, StringComparer.Ordinal);

    private void Record(string target, bool success)
    {
        var o = options.Value;
        var circuit = _circuits.GetOrAdd(target, _ => new Circuit());
        var now = clock.GetUtcNow();
        lock (circuit)
        {
            if (circuit.State == CircuitState.HalfOpen)
            {
                circuit.TrialInFlight = false;
                circuit.Calls.Clear();
                if (success)
                {
                    circuit.State = CircuitState.Closed;
                    logger.LogInformation("Circuit of {Target} closed after a successful trial call", target);
                }
                else Open(circuit, target, now, o);
                return;
            }
            if (circuit.State == CircuitState.Open) return; // a call that started before the circuit opened

            circuit.Calls.Enqueue((now, success));
            var cutoff = now.AddSeconds(-o.WindowSeconds);
            while (circuit.Calls.TryPeek(out var oldest) && oldest.At < cutoff) circuit.Calls.Dequeue();
            var count = circuit.Calls.Count;
            if (count < o.MinimumCalls) return;
            var failures = circuit.Calls.Count(c => !c.Success);
            if (failures >= o.FailureRatio * count)
            {
                circuit.Calls.Clear();
                Open(circuit, target, now, o);
            }
        }
    }

    private void Open(Circuit circuit, string target, DateTimeOffset now, CircuitBreakerOptions o)
    {
        circuit.State = CircuitState.Open;
        circuit.OpenUntil = now.AddSeconds(o.OpenSeconds);
        logger.LogWarning("Circuit of {Target} opened for {Seconds} s after repeated failures", target, o.OpenSeconds);
    }

    private sealed class Circuit
    {
        public CircuitState State = CircuitState.Closed;
        public DateTimeOffset OpenUntil;
        public bool TrialInFlight;
        public readonly Queue<(DateTimeOffset At, bool Success)> Calls = new();
    }
}
