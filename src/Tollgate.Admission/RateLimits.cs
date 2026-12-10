using System.Collections.Concurrent;
using Tollgate.Core.Gateway;

namespace Tollgate.Admission;

/// <summary>Why a key was refused by its limits.</summary>
public enum LimitRefusal { RequestsPerMinute, TokensPerMinute, Concurrency }

/// <summary>The result of admission by rate limits: a lease to release when the response ends, or a refusal.</summary>
public sealed record RateDecision(RateLease? Lease, LimitRefusal? Refusal, int RetryAfterSeconds, int RemainingRequests, int RemainingTokens)
{
    public bool Admitted => Lease is not null;
}

/// <summary>
/// Per-key limits of the policy (FR-LM-01 to FR-LM-03): requests and tokens per minute in a fixed one-minute window, and
/// requests in flight. Tokens are counted as an estimate at admission and corrected with the reported usage when the response
/// ends. Held in memory on one instance (ADR-04). Each decision takes one short lock per key.
/// </summary>
public sealed class KeyRateLimiter(TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, KeyCounters> _keys = new();

    public RateDecision TryAdmit(Guid keyId, PolicyLimits policy, int estimatedTokens)
    {
        var counters = _keys.GetOrAdd(keyId, _ => new KeyCounters());
        var now = clock.GetUtcNow();
        var window = Window(now);
        var retryAfter = Math.Max(1, (int)Math.Ceiling((window.AddMinutes(1) - now).TotalSeconds));
        lock (counters)
        {
            if (counters.Window != window)
            {
                counters.Window = window;
                counters.Requests = 0;
                counters.Tokens = 0;
            }
            int RemainingRequests() => Math.Max(0, policy.RequestsPerMinute - counters.Requests);
            int RemainingTokens() => (int)Math.Max(0, policy.TokensPerMinute - counters.Tokens);

            if (counters.InFlight >= policy.MaxConcurrent)
                return new(null, LimitRefusal.Concurrency, 1, RemainingRequests(), RemainingTokens());
            if (counters.Requests >= policy.RequestsPerMinute)
                return new(null, LimitRefusal.RequestsPerMinute, retryAfter, 0, RemainingTokens());
            if (counters.Tokens + estimatedTokens > policy.TokensPerMinute)
                return new(null, LimitRefusal.TokensPerMinute, retryAfter, RemainingRequests(), RemainingTokens());

            counters.Requests++;
            counters.Tokens += estimatedTokens;
            counters.InFlight++;
            return new(new RateLease(counters, window, estimatedTokens), null, 0, RemainingRequests(), RemainingTokens());
        }
    }

    internal static DateTimeOffset Window(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero);
    }

    internal sealed class KeyCounters
    {
        public DateTimeOffset Window;
        public int Requests;
        public long Tokens;
        public int InFlight;
    }
}

/// <summary>A request in flight. <see cref="Complete"/> releases the concurrency slot and replaces the token estimate.</summary>
public sealed class RateLease
{
    private readonly KeyRateLimiter.KeyCounters _counters;
    private readonly DateTimeOffset _window;
    private readonly int _estimate;
    private int _completed;

    internal RateLease(KeyRateLimiter.KeyCounters counters, DateTimeOffset window, int estimate)
    {
        _counters = counters;
        _window = window;
        _estimate = estimate;
    }

    /// <param name="actualTokens">Tokens the request used, or null to keep the estimate (the provider was never reached).</param>
    public void Complete(int? actualTokens)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 1) return;
        lock (_counters)
        {
            _counters.InFlight--;
            // the correction applies to the window that counted the estimate; a later window starts from zero anyway
            if (actualTokens is { } actual && _counters.Window == _window)
                _counters.Tokens = Math.Max(0, _counters.Tokens - _estimate + actual);
        }
    }
}

/// <summary>
/// Failed authentications per client address in a fixed one-minute window (threat model, "guessing keys"). Every unknown
/// key costs a database lookup, so an address over the limit is refused before the lookup.
/// </summary>
public sealed class FailedAuthLimiter(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private DateTimeOffset _window;

    /// <summary>Seconds to wait when the address is over the limit; null when it may try.</summary>
    public int? RetryAfter(string address, int limit)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            Roll(now);
            return _counts.GetValueOrDefault(address) >= limit
                ? Math.Max(1, (int)Math.Ceiling((_window.AddMinutes(1) - now).TotalSeconds))
                : null;
        }
    }

    public void RecordFailure(string address)
    {
        lock (_gate)
        {
            Roll(clock.GetUtcNow());
            _counts[address] = _counts.GetValueOrDefault(address) + 1;
        }
    }

    private void Roll(DateTimeOffset now)
    {
        var window = KeyRateLimiter.Window(now);
        if (window == _window) return;
        _window = window;
        _counts = new(StringComparer.Ordinal); // the old window's addresses are dropped, so memory stays bounded
    }
}
