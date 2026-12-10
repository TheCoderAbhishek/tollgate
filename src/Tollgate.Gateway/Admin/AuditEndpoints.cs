using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

/// <summary>An audit event with what changed: before and after hold only the changed parts, never a secret (FR-AD-03).</summary>
public sealed record AuditItem(Guid Id, DateTimeOffset CreatedAt, Guid? ActorId, string ActorLabel, string? ActorRole, string Action, string? TargetType,
    Guid? TargetId, string? TargetLabel, JsonElement? Before, JsonElement? After, string? Reason, string? SourceIp);

/// <summary>
/// The audit log (PRD section 14: GET /audit, administrator and security), newest first. "action" matches exactly, or every
/// action under a prefix ending in a dot, such as "key.".
/// </summary>
public static class AuditEndpoints
{
    public static void MapAudit(this RouteGroupBuilder admin)
    {
        admin.MapGroup("/audit").WithTags("Audit").RequireAuthorization(Capabilities.ViewAudit)
            .MapGet("/", ListAsync).WithSummary("Who changed what, and when").ProducesValidationProblem();
    }

    private static async Task<IResult> ListAsync(Guid? id, string? action, string? targetType, Guid? targetId, Guid? actorId,
        DateTimeOffset? from, DateTimeOffset? to, int? page, int? pageSize, TollgateDbContext db, CancellationToken ct)
    {
        if (action is { Length: > 64 }) return AdminResults.Invalid("action", "At most 64 characters.");
        if (from is { } f0 && to is { } t0 && t0 < f0) return AdminResults.Invalid("to", "The end of the period is before its start.");
        var p = Paging.From(page, pageSize);
        var q = db.AuditEvents.AsNoTracking();
        if (id is { } eid) q = q.Where(e => e.Id == eid);
        if (!string.IsNullOrWhiteSpace(action))
            q = action.EndsWith('.') ? q.Where(e => e.Action.StartsWith(action)) : q.Where(e => e.Action == action);
        if (!string.IsNullOrWhiteSpace(targetType)) q = q.Where(e => e.TargetType == targetType);
        if (targetId is { } tid) q = q.Where(e => e.TargetId == tid);
        if (actorId is { } aid) q = q.Where(e => e.ActorId == aid);
        if (from is { } f) q = q.Where(e => e.CreatedAt >= f);
        if (to is { } t) q = q.Where(e => e.CreatedAt < t);

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Skip(p.Skip).Take(p.PageSize).ToListAsync(ct);
        var items = rows.Select(e => new AuditItem(e.Id, e.CreatedAt, e.ActorId, e.ActorLabel, e.ActorRole, e.Action, e.TargetType, e.TargetId,
            e.TargetLabel, RequestEndpoints.Json(e.Before), RequestEndpoints.Json(e.After), e.Reason, e.SourceIp)).ToList();
        return Results.Ok(new PagedList<AuditItem>(items, p.Page, p.PageSize, total));
    }
}
