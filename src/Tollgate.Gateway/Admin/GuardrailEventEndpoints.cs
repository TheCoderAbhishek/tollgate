using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Proxy;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

/// <summary>One replacement, flag, block or failure. Details hold entity types and counts, never a detected value (FR-GR-09).</summary>
public sealed record GuardrailEventItem(Guid Id, DateTimeOffset CreatedAt, string RequestId, Guid? TeamId, Guid? ApplicationId, string? Application,
    string Guardrail, string Action, string Mode, decimal? Score, decimal? Threshold, JsonElement? Details);

/// <summary>
/// Guardrail events, newest first (PRD section 14: GET /guardrail-events, administrator and security). Events are written
/// by the ledger writer with their request, so the latest second or so may not be listed yet.
/// </summary>
public static class GuardrailEventEndpoints
{
    public static void MapGuardrailEvents(this RouteGroupBuilder admin)
    {
        admin.MapGroup("/guardrail-events").WithTags("Guardrail events").RequireAuthorization(Capabilities.ViewAudit)
            .MapGet("/", ListAsync).WithSummary("Replacements, flags, blocks and failures of the guardrails")
            .ProducesValidationProblem();
    }

    private static async Task<IResult> ListAsync(Guid? applicationId, Guid? teamId, string? guardrail, string? action, string? requestId,
        DateTimeOffset? from, DateTimeOffset? to, int? page, int? pageSize, TollgateDbContext db, CancellationToken ct)
    {
        if (guardrail is not null && !GuardrailNames.All.Contains(guardrail))
            return AdminResults.Invalid("guardrail", $"One of: {string.Join(", ", GuardrailNames.All)}.");
        if (action is not null && !GuardrailNames.Actions.Contains(action))
            return AdminResults.Invalid("action", $"One of: {string.Join(", ", GuardrailNames.Actions)}.");
        Guid? request = null;
        if (requestId is not null)
        {
            var raw = requestId.StartsWith("req_", StringComparison.Ordinal) ? requestId[4..] : requestId;
            if (!Guid.TryParse(raw, out var parsed)) return AdminResults.Invalid("requestId", "A request identifier such as req_0193....");
            request = parsed;
        }
        var p = Paging.From(page, pageSize);
        var q = db.GuardrailEvents.AsNoTracking();
        if (applicationId is { } app) q = q.Where(e => e.ApplicationId == app);
        if (teamId is { } team) q = q.Where(e => e.TeamId == team);
        if (guardrail is not null) q = q.Where(e => e.Guardrail == guardrail);
        if (action is not null) q = q.Where(e => e.Action == action);
        if (request is { } r) q = q.Where(e => e.RequestId == r);
        if (from is { } f) q = q.Where(e => e.CreatedAt >= f);
        if (to is { } t) q = q.Where(e => e.CreatedAt < t);

        var total = await q.CountAsync(ct);
        var rows = await (
            from e in q.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Skip(p.Skip).Take(p.PageSize)
            join a in db.Applications on e.ApplicationId equals a.Id into apps
            from a in apps.DefaultIfEmpty()
            select new { Event = e, Application = a == null ? null : a.Name })
            .ToListAsync(ct);
        var items = rows.Select(x => new GuardrailEventItem(x.Event.Id, x.Event.CreatedAt, ProxyErrors.Format(x.Event.RequestId), x.Event.TeamId,
            x.Event.ApplicationId, x.Application, x.Event.Guardrail, x.Event.Action, x.Event.Mode, x.Event.Score, x.Event.Threshold,
            x.Event.Details is null ? null : JsonDocument.Parse(x.Event.Details).RootElement.Clone())).ToList();
        return Results.Ok(new PagedList<GuardrailEventItem>(items, p.Page, p.PageSize, total));
    }
}
