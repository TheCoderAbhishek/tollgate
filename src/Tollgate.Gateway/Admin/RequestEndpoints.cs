using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Proxy;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

/// <summary>A row of the request log (S-04). Money as a string with 6 decimal places; "guardrails" lists guardrail:action pairs.</summary>
public sealed record RequestItem(string Id, DateTimeOffset CreatedAt, Guid? ApplicationId, string? Application, Guid? TeamId, string? Team,
    string? ModelAlias, string? Provider, string? Model, string Outcome, int HttpStatus, int InputTokens, int OutputTokens, bool UsageEstimated,
    string CostUsd, int LatencyMs, int? AddedMs, int FallbackCount, IReadOnlyList<string> Guardrails);

public sealed record RequestPrice(string Provider, string Model, string InputPerMTok, string OutputPerMTok, DateTimeOffset EffectiveFrom);
public sealed record RequestTimings(int LatencyMs, int? AdmitMs, int? GuardMs, int? TtfbMs, int? UpstreamMs, int? AddedMs);
public sealed record RequestPolicy(Guid Id, string Name, bool StoreExcerpt, string Secrets, string Pii, string Injection, decimal InjectionThreshold);
public sealed record RequestBudget(string LimitUsd, string SpentUsd, string RemainingUsd, string Mode);

/// <summary>One request in full (S-05): timings, the provider targets tried, usage and cost, guardrail events, prompt facts.</summary>
public sealed record RequestDetail(string Id, DateTimeOffset CreatedAt, NamedRef? Application, NamedRef? Team, KeyRef? Key, RequestPolicy? Policy,
    string? ModelAlias, string? Provider, string? Model, string Outcome, int HttpStatus, int InputTokens, int OutputTokens, bool UsageEstimated,
    string CostUsd, RequestPrice? Price, RequestTimings Timings, int FallbackCount, JsonElement? Attempts, string? PromptHash, int PromptChars,
    string? Excerpt, string? TraceId, IReadOnlyList<GuardrailEventItem> GuardrailEvents, RequestBudget? Budget);

public sealed record KeyRef(Guid Id, string Name, string Prefix);

/// <summary>
/// The request log (PRD section 14: GET /requests and /requests/{id}, all roles). Read from the ledger, newest first; rows
/// still in the write buffer (a second or two) are not listed yet. No prompt text is kept beyond the optional redacted excerpt.
/// </summary>
public static class RequestEndpoints
{
    public static void MapRequests(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/requests").WithTags("Requests").RequireAuthorization(Capabilities.View);
        g.MapGet("/", ListAsync).WithSummary("The request log, newest first").ProducesValidationProblem();
        g.MapGet("/{id}", GetAsync).WithSummary("One request with its timings, routing, usage and guardrail events")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>Parses req_{guid} or a bare guid.</summary>
    public static bool TryParseId(string? value, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var raw = value.Trim();
        return Guid.TryParse(raw.StartsWith("req_", StringComparison.Ordinal) ? raw[4..] : raw, out id);
    }

    private static async Task<IResult> ListAsync(Guid? applicationId, Guid? teamId, string? outcome, string? model, string? requestId,
        DateTimeOffset? from, DateTimeOffset? to, int? page, int? pageSize, TollgateDbContext db, CancellationToken ct)
    {
        if (outcome is not null && !Outcomes.All.Contains(outcome)) return AdminResults.Invalid("outcome", $"One of: {string.Join(", ", Outcomes.All)}.");
        Guid? request = null;
        if (requestId is not null)
        {
            if (!TryParseId(requestId, out var parsed)) return AdminResults.Invalid("requestId", "A request identifier such as req_0193....");
            request = parsed;
        }
        if (from is { } f0 && to is { } t0 && t0 < f0) return AdminResults.Invalid("to", "The end of the period is before its start.");

        var p = Paging.From(page, pageSize);
        var q = db.Requests.AsNoTracking();
        if (applicationId is { } app) q = q.Where(r => r.ApplicationId == app);
        if (teamId is { } team) q = q.Where(r => r.TeamId == team);
        if (outcome is not null) q = q.Where(r => r.Outcome == outcome);
        if (!string.IsNullOrWhiteSpace(model)) q = q.Where(r => r.ModelAlias == model || r.Model == model);
        if (request is { } id) q = q.Where(r => r.Id == id);
        if (from is { } f) q = q.Where(r => r.CreatedAt >= f);
        if (to is { } t) q = q.Where(r => r.CreatedAt < t);

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip(p.Skip).Take(p.PageSize).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var events = (await db.GuardrailEvents.AsNoTracking().Where(e => ids.Contains(e.RequestId))
                .Select(e => new { e.RequestId, e.Guardrail, e.Action }).ToListAsync(ct))
            .ToLookup(e => e.RequestId, e => $"{e.Guardrail}:{e.Action}");
        var names = await Names(db, ct);

        var items = rows.Select(r => new RequestItem(ProxyErrors.Format(r.Id), r.CreatedAt, r.ApplicationId,
            r.ApplicationId is { } a ? names.Apps.GetValueOrDefault(a) : null, r.TeamId, r.TeamId is { } tm ? names.Teams.GetValueOrDefault(tm) : null,
            r.ModelAlias, r.Provider, r.Model, r.Outcome, r.HttpStatus, r.InputTokens, r.OutputTokens, r.UsageEstimated, Pricing.Format(r.CostUsd),
            r.LatencyMs, Added(r), r.FallbackCount, events[r.Id].Distinct().ToList())).ToList();
        return Results.Ok(new PagedList<RequestItem>(items, p.Page, p.PageSize, total));
    }

    private static async Task<IResult> GetAsync(string id, TollgateDbContext db, BudgetTracker budgets, CancellationToken ct)
    {
        if (!TryParseId(id, out var guid)) return AdminResults.NotFound("The request");
        var r = await db.Requests.AsNoTracking().Where(x => x.Id == guid).FirstOrDefaultAsync(ct);
        if (r is null) return AdminResults.NotFound("The request");

        var app = r.ApplicationId is { } aid
            ? await db.Applications.AsNoTracking().Include(a => a.Team).Include(a => a.Policy).SingleOrDefaultAsync(a => a.Id == aid, ct)
            : null;
        var key = r.VirtualKeyId is { } kid
            ? await db.VirtualKeys.AsNoTracking().Where(k => k.Id == kid).Select(k => new KeyRef(k.Id, k.Name, k.KeyPrefix)).SingleOrDefaultAsync(ct)
            : null;

        RequestPrice? price = null;
        if (r.Provider is not null && r.Model is not null)
            price = await db.ModelPrices.AsNoTracking()
                .Where(m => m.Provider!.Name == r.Provider && m.Model == r.Model && m.EffectiveFrom <= r.CreatedAt)
                .OrderByDescending(m => m.EffectiveFrom)
                .Select(m => new RequestPrice(r.Provider, r.Model, m.InputPerMTok.ToString("0.00####", System.Globalization.CultureInfo.InvariantCulture),
                    m.OutputPerMTok.ToString("0.00####", System.Globalization.CultureInfo.InvariantCulture), m.EffectiveFrom))
                .FirstOrDefaultAsync(ct);

        var events = await db.GuardrailEvents.AsNoTracking().Where(e => e.RequestId == r.Id).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync(ct);
        var eventItems = events.Select(e => new GuardrailEventItem(e.Id, e.CreatedAt, ProxyErrors.Format(e.RequestId), e.TeamId, e.ApplicationId,
            app?.Name, e.Guardrail, e.Action, e.Mode, e.Score, e.Threshold, Json(e.Details))).ToList();

        RequestPolicy? policy = app?.Policy is { } pol
            ? new RequestPolicy(pol.Id, pol.Name, pol.StoreExcerpt, Lower(pol.Guardrails.Secrets.Mode), Lower(pol.Guardrails.Pii.Mode),
                Lower(pol.Guardrails.Injection.Mode), pol.Guardrails.Injection.Threshold)
            : null;

        RequestBudget? budget = null;
        if (app is not null && await db.Budgets.AsNoTracking().SingleOrDefaultAsync(b => b.ApplicationId == app.Id, ct) is { } b)
        {
            var (spent, _) = budgets.Current(BudgetScope.Application, app.Id);
            budget = new RequestBudget(BillingPeriod.Usd(b.LimitUsd, 2), BillingPeriod.Usd(spent, 6), BillingPeriod.Usd(Math.Max(0, b.LimitUsd - spent), 2),
                b.Mode == BudgetMode.Hard ? "hard" : "soft");
        }

        return Results.Ok(new RequestDetail(ProxyErrors.Format(r.Id), r.CreatedAt,
            app is null ? null : new NamedRef(app.Id, app.Name), app?.Team is { } team ? new NamedRef(team.Id, team.Name) : null, key, policy,
            r.ModelAlias, r.Provider, r.Model, r.Outcome, r.HttpStatus, r.InputTokens, r.OutputTokens, r.UsageEstimated, Pricing.Format(r.CostUsd), price,
            new RequestTimings(r.LatencyMs, r.AdmitMs, r.GuardMs, r.TtfbMs, r.UpstreamMs, Added(r)), r.FallbackCount, Json(r.Attempts),
            r.PromptHash?.Trim(), r.PromptChars, r.Excerpt, r.TraceId, eventItems, budget));
    }

    /// <summary>The latency the gateway added: total latency minus the time at the provider (PRD section 7).</summary>
    private static int? Added(RequestRecord r) => r.UpstreamMs is { } up ? Math.Max(0, r.LatencyMs - up) : r.LatencyMs;

    private static string Lower(GuardrailMode mode) => mode.ToString().ToLowerInvariant();

    internal static JsonElement? Json(string? json) => json is null ? null : JsonDocument.Parse(json).RootElement.Clone();

    internal sealed record NameMaps(Dictionary<Guid, string> Apps, Dictionary<Guid, string> Teams);

    internal static async Task<NameMaps> Names(TollgateDbContext db, CancellationToken ct) => new(
        await db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.Name, ct),
        await db.Teams.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct));
}
