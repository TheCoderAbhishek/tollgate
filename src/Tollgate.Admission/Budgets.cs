using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tollgate.Core.Gateway;

namespace Tollgate.Admission;

/// <summary>Spend of the current month, rebuilt from the ledger at start-up (PRD section 12, counters).</summary>
public sealed record SpendTotals(
    IReadOnlyDictionary<Guid, decimal> ByTeam,
    IReadOnlyDictionary<Guid, decimal> ByApplication,
    IReadOnlySet<(Guid BudgetId, int Pct)> Warned);

/// <summary>Reads the month's spend from storage. Implemented over the ledger in Tollgate.Infrastructure.</summary>
public interface ISpendSource
{
    Task<SpendTotals> LoadAsync(DateTimeOffset periodStart, CancellationToken ct);
}

public enum BudgetStatus { Admitted, Refused, NotLoaded }

/// <summary>
/// The budget decision for one request. Refused names the budget that is spent; Admitted carries the reservation to settle
/// and the smallest amount left of the budgets that apply.
/// </summary>
public sealed record BudgetDecision(BudgetStatus Status, BudgetReservation? Reservation, BudgetView? Refusing, decimal SpentUsd, decimal? RemainingUsd);

/// <summary>A threshold of a budget reached for the first time this month (FR-LM-06).</summary>
public sealed record BudgetWarning(BudgetView Budget, int Pct, decimal SpentUsd, DateTimeOffset PeriodStart);

/// <summary>
/// Monthly budgets of teams and applications with reservations (FR-LM-04, FR-LM-05, ADR-04). A request reserves its
/// estimated cost against its team and its application; a hard budget refuses it when spend plus every reservation in flight
/// plus this one would exceed the limit. When the response ends the reservation is replaced by the actual cost; a request
/// that fails releases it. Spend is tracked for every team and application, with or without a budget, so a budget added
/// mid-month starts from the real figure. All state is in memory and guarded by one lock: each decision is a few dictionary
/// lookups.
/// </summary>
public sealed class BudgetTracker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<BudgetTracker> logger)
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private Dictionary<(BudgetScope, Guid), Totals> _totals = [];
    private HashSet<(Guid, int)> _warned = [];
    private readonly HashSet<(BudgetScope, Guid)> _known = [];
    private DateTimeOffset _period = BillingPeriod.StartOf(clock.GetUtcNow());
    private volatile bool _loaded;

    public bool IsLoaded => _loaded;

    /// <summary>Rebuilds the month's totals from the ledger. Called at start-up, and retried by the refresher until it succeeds.</summary>
    public async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded) return;
        await _loading.WaitAsync(ct);
        try
        {
            if (_loaded) return;
            var period = BillingPeriod.StartOf(clock.GetUtcNow());
            SpendTotals totals;
            await using (var scope = scopes.CreateAsyncScope())
                totals = await scope.ServiceProvider.GetRequiredService<ISpendSource>().LoadAsync(period, ct);
            Load(totals, period);
            logger.LogInformation("Budget totals rebuilt from the ledger: {Teams} teams, {Applications} applications", totals.ByTeam.Count, totals.ByApplication.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Budget totals could not be rebuilt from the ledger; requests under a hard budget are refused until they are");
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>
    /// Picks up budgets of teams and applications whose spend the tracker has never counted, from the ledger: after the
    /// nightly reset of the demonstration every team and application is new. Totals already kept in memory are left
    /// alone, because the ledger lags them by up to a flush interval.
    /// </summary>
    public async Task TrackAsync(IReadOnlyCollection<(BudgetScope Scope, Guid Id)> budgetScopes, CancellationToken ct)
    {
        List<(BudgetScope Scope, Guid Id)> unseen;
        lock (_gate)
        {
            unseen = [.. budgetScopes.Where(s => !_known.Contains(s))];
            if (!_loaded || unseen.Count == 0)
            {
                _known.UnionWith(budgetScopes);
                return;
            }
            unseen = [.. unseen.Where(s => !_totals.ContainsKey(s))];
            _known.UnionWith(budgetScopes);
            if (unseen.Count == 0) return;
        }
        try
        {
            var period = BillingPeriod.StartOf(clock.GetUtcNow());
            SpendTotals totals;
            await using (var scope = scopes.CreateAsyncScope())
                totals = await scope.ServiceProvider.GetRequiredService<ISpendSource>().LoadAsync(period, ct);
            lock (_gate)
            {
                if (period != _period) return;
                foreach (var (kind, id) in unseen)
                    if (!_totals.ContainsKey((kind, id)))
                        Get(kind, id).Spent = (kind == BudgetScope.Team ? totals.ByTeam : totals.ByApplication).GetValueOrDefault(id);
                _warned.UnionWith(totals.Warned);
            }
            logger.LogInformation("Spend of {Count} new budget scope(s) read from the ledger", unseen.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate) foreach (var s in unseen) _known.Remove(s); // tried again at the next refresh
            logger.LogError(ex, "Spend of new budget scopes could not be read from the ledger");
        }
    }

    /// <summary>Sets the totals of a period. Reservations in flight are kept.</summary>
    public void Load(SpendTotals totals, DateTimeOffset periodStart)
    {
        lock (_gate)
        {
            if (periodStart != _period) { _period = periodStart; _totals = []; }
            foreach (var t in _totals.Values) t.Spent = 0;
            foreach (var (team, spent) in totals.ByTeam) Get(BudgetScope.Team, team).Spent = spent;
            foreach (var (app, spent) in totals.ByApplication) Get(BudgetScope.Application, app).Spent = spent;
            _warned = [.. totals.Warned];
            _loaded = true;
        }
    }

    public BudgetDecision TryReserve(KeyGrant grant, IReadOnlyList<BudgetView> budgets, decimal amount)
    {
        lock (_gate)
        {
            Roll();
            if (!_loaded && budgets.Any(b => b.IsHard)) return new(BudgetStatus.NotLoaded, null, null, 0, null);
            foreach (var budget in budgets)
            {
                var t = Get(budget.Scope, budget.ScopeId);
                if (budget.IsHard && t.Spent + t.Reserved + amount > budget.LimitUsd)
                    return new(BudgetStatus.Refused, null, budget, t.Spent, Math.Max(0, budget.LimitUsd - t.Spent - t.Reserved));
            }
            var team = Get(BudgetScope.Team, grant.TeamId);
            var app = Get(BudgetScope.Application, grant.ApplicationId);
            team.Reserved += amount;
            app.Reserved += amount;
            decimal? remaining = budgets.Count == 0 ? null
                : budgets.Min(b => Math.Max(0, b.LimitUsd - Get(b.Scope, b.ScopeId).Spent - Get(b.Scope, b.ScopeId).Reserved));
            return new(BudgetStatus.Admitted, new BudgetReservation(_period, grant.TeamId, grant.ApplicationId, amount), null, 0, remaining);
        }
    }

    /// <summary>
    /// Replaces a reservation by the actual cost (zero for a request that failed) and returns the warnings this crossed.
    /// <paramref name="budgets"/> are the budgets in force now, so a limit changed meanwhile is respected.
    /// </summary>
    public IReadOnlyList<BudgetWarning> Settle(BudgetReservation reservation, decimal actualCost, IReadOnlyList<BudgetView> budgets)
    {
        if (!reservation.TrySettle()) return [];
        lock (_gate)
        {
            Roll();
            // a request that began last month is accounted to last month by its ledger row; this month's totals ignore it
            if (reservation.Period != _period) return [];
            var team = Get(BudgetScope.Team, reservation.TeamId);
            var app = Get(BudgetScope.Application, reservation.ApplicationId);
            team.Reserved = Math.Max(0, team.Reserved - reservation.Amount);
            app.Reserved = Math.Max(0, app.Reserved - reservation.Amount);
            team.Spent += actualCost;
            app.Spent += actualCost;

            List<BudgetWarning>? warnings = null;
            foreach (var budget in budgets)
            {
                var spent = Get(budget.Scope, budget.ScopeId).Spent;
                if (spent <= 0) continue;
                foreach (var pct in budget.WarnAtPct < 100 ? [budget.WarnAtPct, 100] : new[] { 100 })
                {
                    if (spent < budget.LimitUsd * pct / 100m || !_warned.Add((budget.Id, pct))) continue;
                    (warnings ??= []).Add(new BudgetWarning(budget, pct, spent, _period));
                }
            }
            return warnings ?? (IReadOnlyList<BudgetWarning>)[];
        }
    }

    /// <summary>Spend and reservations of a scope this month, for the admin API.</summary>
    public (decimal Spent, decimal Reserved) Current(BudgetScope scope, Guid scopeId)
    {
        lock (_gate)
        {
            Roll();
            return _totals.TryGetValue((scope, scopeId), out var t) ? (t.Spent, t.Reserved) : (0, 0);
        }
    }

    private void Roll()
    {
        var period = BillingPeriod.StartOf(clock.GetUtcNow());
        if (period == _period) return;
        _period = period;
        _totals = [];
        _warned = [];
    }

    private Totals Get(BudgetScope scope, Guid id)
    {
        if (!_totals.TryGetValue((scope, id), out var t)) _totals[(scope, id)] = t = new Totals();
        return t;
    }

    private sealed class Totals
    {
        public decimal Spent;
        public decimal Reserved;
    }
}

/// <summary>The estimated cost of a request in flight, held against its team and application (PRD glossary, "Reservation").</summary>
public sealed class BudgetReservation(DateTimeOffset period, Guid teamId, Guid applicationId, decimal amount)
{
    private int _settled;
    public DateTimeOffset Period { get; } = period;
    public Guid TeamId { get; } = teamId;
    public Guid ApplicationId { get; } = applicationId;
    public decimal Amount { get; } = amount;

    internal bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;
}
