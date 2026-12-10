using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record PolicyLimitsDto(int RequestsPerMinute, int TokensPerMinute, int MaxConcurrent, int MaxOutputTokens);
public sealed record PolicyLogging(bool StoreExcerpt);

/// <summary>A policy as the admin API shows it: the default policy document of PRD section 13, with its version for PUT.</summary>
public sealed record PolicyItem(Guid Id, string Name, string? Description, IReadOnlyList<string> AllowedModels, PolicyLimitsDto Limits,
    GuardrailSettings Guardrails, PolicyLogging Logging, int Version, DateTimeOffset UpdatedAt, IReadOnlyList<string> Applications);

/// <summary>
/// Policies (PRD section 14: GET and PUT /policies/{id}, administrator and security). A PUT names the version it read and
/// merges the fields it sends into the policy, so a client can change one guardrail mode without restating the rest.
/// Limits and allowed models may be changed by administrators only; guardrail settings and logging by administrators and
/// security (PRD section 15). Every change is audited in the same transaction and refreshes the policy cache before the
/// response, so it applies to the next request (US-12: within 5 seconds).
/// </summary>
public static class PolicyEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static void MapPolicies(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/policies").WithTags("Policies").RequireAuthorization(Capabilities.ManageGuardrails);

        g.MapGet("/", async (TollgateDbContext db, CancellationToken ct) =>
        {
            var policies = await db.Policies.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
            var apps = await AppsByPolicy(db, ct);
            return Results.Ok(policies.Select(p => Item(p, apps)).ToList());
        }).WithSummary("List policies");

        g.MapGet("/{id:guid}", async (Guid id, TollgateDbContext db, CancellationToken ct) =>
            await db.Policies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) is { } policy
                ? Results.Ok(Item(policy, await AppsByPolicy(db, ct)))
                : AdminResults.NotFound("The policy"))
          .WithSummary("Read a policy");

        g.MapPut("/{id:guid}", async (Guid id, JsonObject body, HttpContext http, IAuthorizationService authz, TollgateDbContext db, AuditTrail audit,
            PolicyCache cache, TimeProvider clock, CancellationToken ct) =>
        {
            if (await db.Policies.SingleOrDefaultAsync(p => p.Id == id, ct) is not { } policy) return AdminResults.NotFound("The policy");
            if (body["version"] is not JsonValue v || !v.TryGetValue<int>(out var version))
                return AdminResults.Invalid("version", "The version of the policy you read is required, so a concurrent change is not overwritten.");
            if (version != policy.Version)
                return AdminResults.Conflict($"The policy was changed since you read it (version {policy.Version}, you sent {version}). Read it again.");

            var current = Document(policy);
            var merged = (JsonObject)current.DeepClone();
            foreach (var (key, value) in body)
                if (key is not ("version" or "id" or "name" or "updatedAt" or "applications")) Merge(merged, key, value);
            Proposed proposed;
            try { proposed = merged.Deserialize<Proposed>(Json) ?? throw new JsonException("empty"); }
            catch (JsonException ex) { return AdminResults.Invalid("body", $"The policy document is not valid: {ex.Message}"); }

            var errors = Validate(proposed, await db.ModelRoutes.Select(r => r.Alias).Distinct().ToListAsync(ct));
            if (errors.Count > 0) return AdminResults.Invalid(errors);

            var limitsChanged = !proposed.AllowedModels.Order(StringComparer.Ordinal).SequenceEqual(policy.AllowedModels.Order(StringComparer.Ordinal))
                || proposed.Limits != new PolicyLimitsDto(policy.RequestsPerMinute, policy.TokensPerMinute, policy.MaxConcurrent, policy.MaxOutputTokens);
            if (limitsChanged && !(await authz.AuthorizeAsync(http.User, Capabilities.ManageLimits)).Succeeded)
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                    detail: "Only administrators may change limits and allowed models. Guardrail settings and logging may be changed by security.");

            var before = Changed(current, merged, out var after);
            if (before.Count == 0) return Results.Ok(Item(policy, await AppsByPolicy(db, ct)));
            policy.Description = proposed.Description;
            policy.AllowedModels = proposed.AllowedModels.Distinct(StringComparer.Ordinal).ToList();
            policy.RequestsPerMinute = proposed.Limits.RequestsPerMinute;
            policy.TokensPerMinute = proposed.Limits.TokensPerMinute;
            policy.MaxConcurrent = proposed.Limits.MaxConcurrent;
            policy.MaxOutputTokens = proposed.Limits.MaxOutputTokens;
            policy.Guardrails = proposed.Guardrails with { Pii = proposed.Guardrails.Pii with { Entities = [.. proposed.Guardrails.Pii.Entities.Distinct(StringComparer.Ordinal)] } };
            policy.StoreExcerpt = proposed.Logging.StoreExcerpt;
            policy.UpdatedAt = clock.GetUtcNow();
            policy.Version++;
            audit.Record(db, AuditActions.PolicyUpdated, "policy", policy.Id, policy.Name, before: before, after: after);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return AdminResults.Conflict("The policy was changed by someone else at the same moment. Read it again."); }
            await cache.RefreshAsync(ct); // the next request is guarded under the new settings
            return Results.Ok(Item(policy, await AppsByPolicy(db, ct)));
        }).WithSummary("Change a policy: send its version and the fields to change")
          .Accepts<JsonObject>("application/json")
          .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status403Forbidden);
    }

    /// <summary>The editable part of a policy document after the merge.</summary>
    private sealed record Proposed(string? Description, List<string> AllowedModels, PolicyLimitsDto Limits, GuardrailSettings Guardrails, PolicyLogging Logging);

    private static JsonObject Document(Policy p) => JsonSerializer.SerializeToNode(new Proposed(p.Description, p.AllowedModels,
        new PolicyLimitsDto(p.RequestsPerMinute, p.TokensPerMinute, p.MaxConcurrent, p.MaxOutputTokens), p.Guardrails, new PolicyLogging(p.StoreExcerpt)), Json)!.AsObject();

    /// <summary>JSON merge: objects merge field by field; anything else (arrays, values, null) replaces.</summary>
    private static void Merge(JsonObject target, string key, JsonNode? value)
    {
        if (value is JsonObject patch && target[key] is JsonObject existing)
        {
            foreach (var (k, v) in patch) Merge(existing, k, v);
            return;
        }
        target[key] = value?.DeepClone();
    }

    /// <summary>The top-level parts that changed, before and after, for the audit trail.</summary>
    private static Dictionary<string, JsonNode?> Changed(JsonObject before, JsonObject after, out Dictionary<string, JsonNode?> changedAfter)
    {
        var old = new Dictionary<string, JsonNode?>();
        changedAfter = [];
        foreach (var (key, value) in after)
        {
            if (JsonNode.DeepEquals(before[key], value)) continue;
            old[key] = before[key]?.DeepClone();
            changedAfter[key] = value?.DeepClone();
        }
        return old;
    }

    private static Dictionary<string, string[]> Validate(Proposed p, List<string> aliases)
    {
        var errors = new Dictionary<string, string[]>();
        if (p.Description is { Length: > 500 }) errors["description"] = ["At most 500 characters."];
        if (p.AllowedModels is null || p.AllowedModels.Count == 0) errors["allowedModels"] = ["At least one model alias."];
        else if (p.AllowedModels.FirstOrDefault(a => !aliases.Contains(a)) is { } unknown) errors["allowedModels"] = [$"'{unknown}' is not a routed model alias."];
        var l = p.Limits;
        if (l is null) errors["limits"] = ["The limits are required."];
        else
        {
            if (l.RequestsPerMinute is < 1 or > 100_000) errors["limits.requestsPerMinute"] = ["From 1 to 100000."];
            if (l.TokensPerMinute is < 1 or > 100_000_000) errors["limits.tokensPerMinute"] = ["From 1 to 100000000."];
            if (l.MaxConcurrent is < 1 or > 1_000) errors["limits.maxConcurrent"] = ["From 1 to 1000."];
            if (l.MaxOutputTokens is < 1 or > 1_000_000) errors["limits.maxOutputTokens"] = ["From 1 to 1000000."];
        }
        var g = p.Guardrails;
        if (g?.Secrets is null || g.Pii is null || g.Injection is null || p.Logging is null) errors["guardrails"] = ["The guardrail settings and logging are required."];
        else
        {
            if (g.Injection.Threshold is < 0 or > 1 || decimal.Round(g.Injection.Threshold, 3) != g.Injection.Threshold)
                errors["guardrails.injection.threshold"] = ["A number from 0 to 1 with at most 3 decimals."];
            if (g.Pii.Entities is null || g.Pii.Entities.Any(e => !PiiEntities.All.Contains(e)))
                errors["guardrails.pii.entities"] = [$"Entities from: {string.Join(", ", PiiEntities.All)}."];
        }
        return errors;
    }

    private static async Task<ILookup<Guid, string>> AppsByPolicy(TollgateDbContext db, CancellationToken ct) =>
        (await db.Applications.AsNoTracking().Select(a => new { a.PolicyId, a.Name }).ToListAsync(ct)).ToLookup(a => a.PolicyId, a => a.Name);

    private static PolicyItem Item(Policy p, ILookup<Guid, string> apps) => new(p.Id, p.Name, p.Description, p.AllowedModels.Order(StringComparer.Ordinal).ToList(),
        new PolicyLimitsDto(p.RequestsPerMinute, p.TokensPerMinute, p.MaxConcurrent, p.MaxOutputTokens), p.Guardrails, new PolicyLogging(p.StoreExcerpt),
        p.Version, p.UpdatedAt, apps[p.Id].Order(StringComparer.Ordinal).ToList());
}
