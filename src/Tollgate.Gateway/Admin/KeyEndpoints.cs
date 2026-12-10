using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Keys;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record CreateKeyRequest(string? Name, DateTimeOffset? ExpiresAt);
public sealed record KeyView(Guid Id, string Name, string Prefix, KeyStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? RotatedAt,
    DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt);
public sealed record IssuedKeyView(Guid Id, Guid ApplicationId, string Name, string Prefix, string Secret, DateTimeOffset? ExpiresAt, string Note);

/// <summary>
/// Virtual keys (FR-KY-02, FR-KY-03, US-02). The secret appears in exactly one response, the one that creates or rotates
/// the key, and that response is marked no-store. Lists and the audit trail show only the 12-character prefix.
/// </summary>
public static class KeyEndpoints
{
    private const string Once = "The secret is shown only in this response. Store it in a secret store; Tollgate keeps only its hash.";

    public static void MapKeys(this RouteGroupBuilder admin)
    {
        var apps = admin.MapGroup("/applications/{applicationId:guid}/keys").WithTags("Keys");

        apps.MapGet("/", async (Guid applicationId, TollgateDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            if (!await db.Applications.AnyAsync(a => a.Id == applicationId, ct)) return AdminResults.NotFound("The application");
            var now = clock.GetUtcNow();
            var keys = await db.VirtualKeys.AsNoTracking().Where(k => k.ApplicationId == applicationId).OrderByDescending(k => k.CreatedAt).ToListAsync(ct);
            return Results.Ok(keys.Select(k => View(k, now)));
        }).RequireAuthorization(Capabilities.ViewKeys).WithSummary("List the keys of an application (prefixes only)");

        apps.MapPost("/", async (Guid applicationId, CreateKeyRequest body, HttpContext http, TollgateDbContext db, AuditTrail audit, PolicyCache cache, TimeProvider clock, CancellationToken ct) =>
        {
            var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
            if (app is null) return AdminResults.NotFound("The application");
            var now = clock.GetUtcNow();
            var name = body.Name?.Trim() ?? "";
            var errors = new Dictionary<string, string[]>();
            if (name.Length is 0 or > 80) errors["name"] = ["A name of 1 to 80 characters is required, for example production."];
            if (body.ExpiresAt is { } e && e <= now) errors["expiresAt"] = ["The expiry must be in the future."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);

            var issued = VirtualKeySecret.Issue();
            var key = new VirtualKey
            {
                ApplicationId = app.Id, Name = name, KeyHash = issued.Hash, KeyPrefix = issued.Prefix, CreatedAt = now,
                CreatedBy = http.User.UserId(), ExpiresAt = body.ExpiresAt?.ToUniversalTime(),
            };
            db.VirtualKeys.Add(key);
            audit.Record(db, AuditActions.KeyCreated, "key", key.Id, $"{app.Name} · {name}",
                after: new { application = app.Name, key.Name, prefix = key.KeyPrefix, key.ExpiresAt });
            await db.SaveChangesAsync(ct);
            await cache.RefreshAsync(ct); // the proxy sees the change at once (FR-KY-03: revocation within 5 seconds)
            NoStore(http);
            return Results.Created($"/admin/v1/keys/{key.Id}", new IssuedKeyView(key.Id, app.Id, key.Name, key.KeyPrefix, issued.Secret, key.ExpiresAt, Once));
        }).RequireAuthorization(Capabilities.ManageApplications).WithSummary("Create a key; the secret is returned once")
          .ProducesValidationProblem();

        var keys = admin.MapGroup("/keys").WithTags("Keys");

        keys.MapPost("/{id:guid}/rotate", async (Guid id, HttpContext http, TollgateDbContext db, AuditTrail audit, PolicyCache cache, TimeProvider clock, CancellationToken ct) =>
        {
            var key = await db.VirtualKeys.Include(k => k.Application).SingleOrDefaultAsync(k => k.Id == id, ct);
            if (key is null) return AdminResults.NotFound("The key");
            var now = clock.GetUtcNow();
            switch (key.StatusAt(now))
            {
                case KeyStatus.Revoked: return AdminResults.Conflict("A revoked key cannot be rotated. Create a new key.");
                case KeyStatus.Expired: return AdminResults.Conflict("An expired key cannot be rotated. Create a new key.");
            }
            var oldPrefix = key.KeyPrefix;
            var issued = VirtualKeySecret.Issue();
            key.KeyHash = issued.Hash;
            key.KeyPrefix = issued.Prefix;
            key.RotatedAt = now;
            audit.Record(db, AuditActions.KeyRotated, "key", key.Id, $"{key.Application!.Name} · {key.Name}",
                before: new { prefix = oldPrefix }, after: new { prefix = key.KeyPrefix });
            await db.SaveChangesAsync(ct);
            await cache.RefreshAsync(ct); // the proxy sees the change at once (FR-KY-03: revocation within 5 seconds)
            NoStore(http);
            return Results.Ok(new IssuedKeyView(key.Id, key.ApplicationId, key.Name, key.KeyPrefix, issued.Secret, key.ExpiresAt, Once));
        }).RequireAuthorization(Capabilities.ManageApplications).WithSummary("Replace the secret of a key; the new secret is returned once")
          .ProducesProblem(StatusCodes.Status409Conflict);

        keys.MapDelete("/{id:guid}", async (Guid id, TollgateDbContext db, AuditTrail audit, PolicyCache cache, TimeProvider clock, CancellationToken ct) =>
        {
            var key = await db.VirtualKeys.Include(k => k.Application).SingleOrDefaultAsync(k => k.Id == id, ct);
            if (key is null) return AdminResults.NotFound("The key");
            if (key.RevokedAt is not null) return Results.NoContent(); // already revoked: idempotent, nothing new to audit
            key.RevokedAt = clock.GetUtcNow();
            audit.Record(db, AuditActions.KeyRevoked, "key", key.Id, $"{key.Application!.Name} · {key.Name}",
                before: new { status = "active", prefix = key.KeyPrefix }, after: new { status = "revoked", prefix = key.KeyPrefix });
            await db.SaveChangesAsync(ct);
            await cache.RefreshAsync(ct); // the proxy sees the change at once (FR-KY-03: revocation within 5 seconds)
            return Results.NoContent();
        }).RequireAuthorization(Capabilities.ManageApplications).WithSummary("Revoke a key");
    }

    private static KeyView View(VirtualKey k, DateTimeOffset now) =>
        new(k.Id, k.Name, k.KeyPrefix, k.StatusAt(now), k.CreatedAt, k.RotatedAt, k.ExpiresAt, k.RevokedAt, k.LastUsedAt);

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
    }
}
