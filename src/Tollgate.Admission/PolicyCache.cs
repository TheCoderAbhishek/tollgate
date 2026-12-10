using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tollgate.Core.Gateway;

namespace Tollgate.Admission;

/// <summary>Reads the snapshot from storage. Implemented over the database in Tollgate.Infrastructure.</summary>
public interface ISnapshotSource
{
    Task<GatewaySnapshot> LoadAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>One key by hash, when it is not in the snapshot (created since the last refresh). Null when unknown, revoked or expired.</summary>
    Task<KeyGrant?> FindKeyAsync(string hash, DateTimeOffset now, CancellationToken ct);
}

public sealed class PolicyCacheOptions
{
    public const string Section = "PolicyCache";
    /// <summary>Full refresh interval. Administrative changes refresh at once; this catches changes made elsewhere.</summary>
    public int RefreshSeconds { get; set; } = 60;
}

/// <summary>
/// Keys, policies, routes and prices in memory (PRD section 12). The proxy path reads <see cref="Current"/> and never waits
/// for the database, except for a key that is not in the snapshot. If a refresh fails, the previous snapshot stays in use.
/// </summary>
public sealed class PolicyCache(IServiceScopeFactory scopes, TimeProvider clock, ILogger<PolicyCache> logger)
{
    private const int MaxLateKeys = 10_000;
    private volatile GatewaySnapshot _current = GatewaySnapshot.Empty;
    private readonly ConcurrentDictionary<string, KeyGrant> _late = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private long _generation;

    public GatewaySnapshot Current => _current;
    public bool IsLoaded => !ReferenceEquals(_current, GatewaySnapshot.Empty);

    /// <summary>Loads a new snapshot. Called at start, on a timer, and after every administrative change to keys or policies.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<ISnapshotSource>().LoadAsync(clock.GetUtcNow(), ct);
            Interlocked.Increment(ref _generation);
            _current = snapshot;
            _late.Clear();
            logger.LogDebug("Policy cache refreshed: {Keys} keys", snapshot.KeyCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Policy cache refresh failed; the snapshot loaded at {LoadedAt} stays in use", _current.LoadedAt);
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>The grant of a key hash: from the snapshot, else from the database (PRD section 6: "Database on a cache miss").</summary>
    public async ValueTask<KeyGrant?> FindKeyAsync(string hash, CancellationToken ct)
    {
        if (_current.FindKey(hash) is { } grant) return grant;
        if (_late.TryGetValue(hash, out grant)) return grant;

        var generation = Interlocked.Read(ref _generation);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            grant = await scope.ServiceProvider.GetRequiredService<ISnapshotSource>().FindKeyAsync(hash, clock.GetUtcNow(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Key lookup on a cache miss failed");
            return null;
        }
        // a refresh that ran meanwhile may have seen a revocation: keep the answer only if none did
        if (grant is not null && Interlocked.Read(ref _generation) == generation && _late.Count < MaxLateKeys) _late[hash] = grant;
        return grant;
    }
}

/// <summary>
/// Loads the policy cache and rebuilds the budget totals before the gateway takes traffic, then refreshes the cache on a timer
/// (and retries the totals until they load).
/// </summary>
public sealed class PolicyCacheRefresher(PolicyCache cache, BudgetTracker budgets, IOptions<PolicyCacheOptions> options, TimeProvider clock) : BackgroundService
{
    public override async Task StartAsync(CancellationToken ct)
    {
        await cache.RefreshAsync(ct);
        await budgets.EnsureLoadedAsync(ct);
        await budgets.TrackAsync(cache.Current.BudgetScopes, ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.RefreshSeconds)), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await cache.RefreshAsync(stoppingToken);
                await budgets.EnsureLoadedAsync(stoppingToken);
                await budgets.TrackAsync(cache.Current.BudgetScopes, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
