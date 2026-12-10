using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record RateLimits(int RequestsPerMinute, int TokensPerMinute, int MaxConcurrent);
public sealed record BudgetUse(Guid Id, string LimitUsd, string Mode, int WarnAtPct, string SpentUsd, decimal UsedPct);

/// <summary>
/// An application with its limits, budget use and status, for the overview (S-02) and keys and budgets (S-03). Status is
/// over_budget at 100% of the budget, near_limit from its warning percentage, no_active_key when no key can call, else active.
/// </summary>
public sealed record ApplicationSummary(Guid Id, string Name, NamedRef Team, NamedRef Policy, RateLimits Limits, int ActiveKeys, string? KeyPrefix,
    BudgetUse? Budget, string Status, DateTimeOffset? LastUsedAt);

public sealed record ApplicationSummaries(DateTimeOffset PeriodStart, DateTimeOffset ResetsAt, IReadOnlyList<ApplicationSummary> Items, Dictionary<string, int> Counts);

public sealed record TeamSpend(Guid Id, string Name, string SpentUsd, string? BudgetUsd, decimal? UsedPct);

/// <summary>
/// The overview (S-02): spend this month against the sum of the team budgets, what the guardrails stopped, spend by team and
/// the applications closest to their budgets. Spend comes from the gateway's own totals (requests in the write buffer
/// included); counts come from the ledger. A team filter narrows every figure on the page.
/// </summary>
public sealed record Overview(DateTimeOffset PeriodStart, DateTimeOffset ResetsAt, Guid? TeamId, string SpentUsd, string BudgetUsd, decimal UsedPct,
    long Requests, long Completed, long Rejected, long Blocked, long Redacted, long Flagged, long GuardrailErrors, long BudgetRefused,
    IReadOnlyList<TeamSpend> Teams, IReadOnlyList<ApplicationSummary> Applications);

public static class OverviewEndpoints
{
    public const string OverBudget = "over_budget", NearLimit = "near_limit", NoActiveKey = "no_active_key", Active = "active";

    public static void MapOverview(this RouteGroupBuilder admin)
    {
        admin.MapGet("/overview", OverviewAsync).WithTags("Overview").RequireAuthorization(Capabilities.View)
            .WithSummary("Spend this month, what was stopped, spend by team and applications by budget use");
        admin.MapGet("/applications/summary", async (Guid? teamId, TollgateDbContext db, BudgetTracker budgets, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var items = await SummariesAsync(db, budgets, now, teamId, withKeys: true, ct);
            var counts = items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
            counts["all"] = items.Count;
            return Results.Ok(new ApplicationSummaries(BillingPeriod.StartOf(now), BillingPeriod.NextStart(now), items, counts));
        }).WithTags("Applications").RequireAuthorization(Capabilities.ViewKeys)
          .WithSummary("Applications with their key prefix, limits, budget use and status");
    }

    private static async Task<IResult> OverviewAsync(Guid? teamId, TollgateDbContext db, BudgetTracker budgets, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var period = BillingPeriod.StartOf(now);
        var teams = await db.Teams.AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);
        if (teamId is { } tid && teams.All(t => t.Id != tid)) return AdminResults.Invalid("teamId", "No team has this id.");
        var teamBudgets = await db.Budgets.AsNoTracking().Where(b => b.TeamId != null).ToDictionaryAsync(b => b.TeamId!.Value, ct);

        var teamRows = teams.Select(t =>
        {
            var (spent, _) = budgets.Current(BudgetScope.Team, t.Id);
            var limit = teamBudgets.TryGetValue(t.Id, out var b) ? b.LimitUsd : (decimal?)null;
            return (Team: t, Spent: spent, Limit: limit);
        }).OrderByDescending(x => x.Spent).ToList();
        var scoped = teamRows.Where(x => teamId is null || x.Team.Id == teamId).ToList();
        var spentTotal = scoped.Sum(x => x.Spent);
        var budgetTotal = scoped.Sum(x => x.Limit ?? 0);

        var requests = db.Requests.AsNoTracking().Where(r => r.CreatedAt >= period);
        if (teamId is { } t1) requests = requests.Where(r => r.TeamId == t1);
        var byOutcome = await requests.GroupBy(r => r.Outcome).Select(g => new { g.Key, Count = g.LongCount() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var events = db.GuardrailEvents.AsNoTracking().Where(e => e.CreatedAt >= period);
        if (teamId is { } t2) events = events.Where(e => e.TeamId == t2);
        var redacted = await events.Where(e => e.Action == "replaced").Select(e => e.RequestId).Distinct().LongCountAsync(ct);
        var flagged = await events.Where(e => e.Action == "flagged").Select(e => e.RequestId).Distinct().LongCountAsync(ct);
        var errors = await events.Where(e => e.Action == "error").LongCountAsync(ct);

        var total = byOutcome.Values.Sum();
        var completed = byOutcome.GetValueOrDefault(Outcomes.Completed);
        var rejected = byOutcome.Where(kv => kv.Key is not (Outcomes.Completed or Outcomes.ProviderError or Outcomes.ProviderUnavailable or Outcomes.ClientDisconnected))
            .Sum(kv => kv.Value);

        var apps = await SummariesAsync(db, budgets, now, teamId, withKeys: false, ct);
        return Results.Ok(new Overview(period, BillingPeriod.NextStart(now), teamId, BillingPeriod.Usd(spentTotal, 2), BillingPeriod.Usd(budgetTotal, 2),
            Pct(spentTotal, budgetTotal), total, completed, rejected, byOutcome.GetValueOrDefault(Outcomes.Blocked), redacted, flagged, errors,
            byOutcome.GetValueOrDefault(Outcomes.BudgetExceeded),
            teamRows.Select(x => new TeamSpend(x.Team.Id, x.Team.Name, BillingPeriod.Usd(x.Spent, 2), x.Limit is { } l ? BillingPeriod.Usd(l, 2) : null,
                x.Limit is { } l2 ? Pct(x.Spent, l2) : null)).ToList(),
            apps));
    }

    internal static async Task<List<ApplicationSummary>> SummariesAsync(TollgateDbContext db, BudgetTracker budgets, DateTimeOffset now, Guid? teamId,
        bool withKeys, CancellationToken ct)
    {
        var apps = await db.Applications.AsNoTracking().Include(a => a.Team).Include(a => a.Policy).Include(a => a.Keys)
            .Where(a => teamId == null || a.TeamId == teamId).ToListAsync(ct);
        var appBudgets = await db.Budgets.AsNoTracking().Where(b => b.ApplicationId != null).ToDictionaryAsync(b => b.ApplicationId!.Value, ct);
        return apps.Select(a =>
        {
            var active = a.Keys.Where(k => k.StatusAt(now) == KeyStatus.Active).OrderByDescending(k => k.CreatedAt).ToList();
            // the application's own key, not the one the demo traffic generator adds beside it
            var display = active.FirstOrDefault(k => k.Name != Hosting.DemoTrafficGenerator.KeyName) ?? active.FirstOrDefault()
                ?? a.Keys.OrderByDescending(k => k.CreatedAt).FirstOrDefault();
            BudgetUse? use = null;
            if (appBudgets.TryGetValue(a.Id, out var b))
            {
                var (spent, _) = budgets.Current(BudgetScope.Application, a.Id);
                use = new BudgetUse(b.Id, BillingPeriod.Usd(b.LimitUsd, 2), b.Mode == BudgetMode.Hard ? "hard" : "soft", b.WarnAtPct,
                    BillingPeriod.Usd(spent, 6), Pct(spent, b.LimitUsd));
            }
            var status = use is { UsedPct: >= 100 } ? OverBudget
                : use is { } u && u.UsedPct >= u.WarnAtPct ? NearLimit
                : active.Count == 0 ? NoActiveKey
                : Active;
            var p = a.Policy!;
            return new ApplicationSummary(a.Id, a.Name, new NamedRef(a.Team!.Id, a.Team.Name), new NamedRef(p.Id, p.Name),
                new RateLimits(p.RequestsPerMinute, p.TokensPerMinute, p.MaxConcurrent), active.Count, withKeys ? display?.KeyPrefix : null,
                use, status, a.Keys.Max(k => k.LastUsedAt));
        }).OrderByDescending(s => s.Budget?.UsedPct ?? -1).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    private static decimal Pct(decimal spent, decimal limit) => limit > 0 ? Math.Round(spent * 100 / limit, 1) : spent > 0 ? 100 : 0;
}
