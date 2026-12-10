using Tollgate.Core.Model;

namespace Tollgate.Core.Gateway;

/// <summary>What a valid virtual key grants: its application, team and policy. Held in memory by the policy cache.</summary>
public sealed record KeyGrant(Guid KeyId, string KeyPrefix, Guid ApplicationId, string ApplicationName, Guid TeamId, Guid PolicyId, DateTimeOffset? ExpiresAt)
{
    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } e && e <= now;
}

/// <summary>The limits and guardrail settings of a policy that the proxy path needs.</summary>
public sealed record PolicyLimits(Guid Id, string Name, IReadOnlySet<string> AllowedModels, int RequestsPerMinute, int TokensPerMinute, int MaxConcurrent, int MaxOutputTokens)
{
    public GuardrailSettings Guardrails { get; init; } = GuardrailSettings.Default();
    /// <summary>A redacted excerpt of at most 200 characters is stored with the ledger row (FR-AC-06).</summary>
    public bool StoreExcerpt { get; init; }
}

/// <summary>One target of a model alias: a provider by name and the model name at that provider (FR-RT-01).</summary>
public sealed record RouteTarget(string Provider, string Model, int Position)
{
    public string Label => $"{Provider}/{Model}";
}

/// <summary>Whose spend a budget limits.</summary>
public enum BudgetScope { Team, Application }

/// <summary>A monthly budget as the proxy path needs it (FR-LM-04). ScopeName is for error messages.</summary>
public sealed record BudgetView(Guid Id, BudgetScope Scope, Guid ScopeId, string ScopeName, decimal LimitUsd, bool IsHard, int WarnAtPct);

public sealed record ModelPriceView(string Provider, string Model, decimal InputPerMTok, decimal OutputPerMTok, DateTimeOffset EffectiveFrom);

/// <summary>Tokens reported by a provider, or estimated when it reported none.</summary>
public readonly record struct TokenUsage(int PromptTokens, int CompletionTokens)
{
    public int TotalTokens => PromptTokens + CompletionTokens;
}

/// <summary>
/// An immutable copy of keys, policies, routes and prices. The proxy path reads only this, so it never waits for the database
/// (PRD section 12: the policy cache). A refresh builds a new snapshot and swaps it in whole.
/// </summary>
public sealed class GatewaySnapshot
{
    public static readonly GatewaySnapshot Empty = new([], [], [], [], DateTimeOffset.MinValue);

    private readonly Dictionary<string, KeyGrant> _keys;
    private readonly Dictionary<Guid, PolicyLimits> _policies;
    private readonly Dictionary<string, RouteTarget[]> _routes;
    private readonly ILookup<(string Provider, string Model), ModelPriceView> _prices;
    private readonly Dictionary<(BudgetScope, Guid), BudgetView> _budgets;

    public GatewaySnapshot(IEnumerable<KeyValuePair<string, KeyGrant>> keysByHash, IEnumerable<PolicyLimits> policies,
        IEnumerable<KeyValuePair<string, RouteTarget>> routes, IEnumerable<ModelPriceView> prices, DateTimeOffset loadedAt,
        IEnumerable<BudgetView>? budgets = null)
    {
        _budgets = (budgets ?? []).ToDictionary(b => (b.Scope, b.ScopeId));
        _keys = new Dictionary<string, KeyGrant>(keysByHash, StringComparer.Ordinal);
        _policies = policies.ToDictionary(p => p.Id);
        _routes = routes.GroupBy(r => r.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Value).OrderBy(t => t.Position).ToArray(), StringComparer.Ordinal);
        _prices = prices.OrderByDescending(p => p.EffectiveFrom).ToLookup(p => (p.Provider, p.Model));
        LoadedAt = loadedAt;
    }

    public DateTimeOffset LoadedAt { get; }
    /// <summary>The teams and applications that have a budget.</summary>
    public IReadOnlyCollection<(BudgetScope Scope, Guid Id)> BudgetScopes => _budgets.Keys;
    public int KeyCount => _keys.Count;

    public KeyGrant? FindKey(string hash) => _keys.GetValueOrDefault(hash);
    public PolicyLimits? Policy(Guid id) => _policies.GetValueOrDefault(id);
    public IReadOnlyList<RouteTarget> Targets(string alias) => _routes.TryGetValue(alias, out var t) ? t : [];

    /// <summary>The budgets that apply to a key: its team's and its application's, where set.</summary>
    public IReadOnlyList<BudgetView> BudgetsFor(KeyGrant grant)
    {
        var found = new List<BudgetView>(2);
        if (_budgets.TryGetValue((BudgetScope.Team, grant.TeamId), out var team)) found.Add(team);
        if (_budgets.TryGetValue((BudgetScope.Application, grant.ApplicationId), out var app)) found.Add(app);
        return found;
    }

    public BudgetView? Budget(BudgetScope scope, Guid scopeId) => _budgets.GetValueOrDefault((scope, scopeId));

    /// <summary>The price in force at <paramref name="at"/>: the latest one that took effect on or before it (FR-AC-03).</summary>
    public ModelPriceView? PriceAt(string provider, string model, DateTimeOffset at) =>
        _prices[(provider, model)].FirstOrDefault(p => p.EffectiveFrom <= at);
}
