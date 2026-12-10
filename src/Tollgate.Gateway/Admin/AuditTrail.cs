using System.Text.Json;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

/// <summary>
/// Adds audit events to the unit of work of the change they describe, so that the change and its record are saved in one
/// transaction (PRD section 12: "every change writes an audit event in the same transaction"). The actor, address and
/// browser come from the current request.
/// </summary>
public sealed class AuditTrail(IHttpContextAccessor http, TimeProvider clock)
{
    public void Record(TollgateDbContext db, string action, string? targetType = null, Guid? targetId = null, string? targetLabel = null,
        object? before = null, object? after = null, string? reason = null,
        string? actorLabel = null, Guid? actorId = null, string? actorRole = null)
    {
        var ctx = http.HttpContext;
        var user = ctx?.User;
        db.AuditEvents.Add(new AuditEvent
        {
            CreatedAt = clock.GetUtcNow(),
            ActorId = actorId ?? user?.UserId(),
            ActorLabel = actorLabel ?? user?.Email() ?? "system",
            ActorRole = actorRole ?? user?.Role(),
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            TargetLabel = targetLabel,
            Before = before is null ? null : JsonSerializer.Serialize(before, TollgateDbContext.Json),
            After = after is null ? null : JsonSerializer.Serialize(after, TollgateDbContext.Json),
            Reason = reason,
            SourceIp = ctx?.Connection.RemoteIpAddress?.ToString(),
            UserAgent = ctx?.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? (ua.Length > 300 ? ua[..300] : ua) : null,
        });
    }
}
