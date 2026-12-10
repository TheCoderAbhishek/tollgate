using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;

namespace Tollgate.Infrastructure.Data;

/// <summary>Builds the policy cache snapshot from the database. Revoked and expired keys are left out.</summary>
public sealed class DbSnapshotSource(TollgateDbContext db) : ISnapshotSource
{
    public async Task<GatewaySnapshot> LoadAsync(DateTimeOffset now, CancellationToken ct)
    {
        var keys = await Grants(now).ToListAsync(ct);
        var policies = await db.Policies.AsNoTracking().ToListAsync(ct);
        var routes = await db.ModelRoutes.AsNoTracking()
            .Select(r => new { r.Alias, Provider = r.Provider!.Name, r.Model, r.Position }).ToListAsync(ct);
        var prices = await db.ModelPrices.AsNoTracking()
            .Select(p => new ModelPriceView(p.Provider!.Name, p.Model, p.InputPerMTok, p.OutputPerMTok, p.EffectiveFrom)).ToListAsync(ct);
        var budgets = await (
            from b in db.Budgets.AsNoTracking()
            join t in db.Teams on b.TeamId equals t.Id into teams
            from t in teams.DefaultIfEmpty()
            join a in db.Applications on b.ApplicationId equals a.Id into apps
            from a in apps.DefaultIfEmpty()
            select new { b.Id, b.TeamId, b.ApplicationId, TeamName = t == null ? null : t.Name, AppName = a == null ? null : a.Name, b.LimitUsd, b.Mode, b.WarnAtPct })
            .ToListAsync(ct);

        return new GatewaySnapshot(
            keys.Select(k => KeyValuePair.Create(k.Hash, k.Grant)),
            policies.Select(p => new PolicyLimits(p.Id, p.Name, p.AllowedModels.ToHashSet(StringComparer.Ordinal),
                p.RequestsPerMinute, p.TokensPerMinute, p.MaxConcurrent, p.MaxOutputTokens) { Guardrails = p.Guardrails, StoreExcerpt = p.StoreExcerpt }),
            routes.Select(r => KeyValuePair.Create(r.Alias, new RouteTarget(r.Provider, r.Model, r.Position))),
            prices,
            now,
            budgets.Select(b => b.TeamId is { } team
                ? new BudgetView(b.Id, BudgetScope.Team, team, b.TeamName ?? "", b.LimitUsd, b.Mode == BudgetMode.Hard, b.WarnAtPct)
                : new BudgetView(b.Id, BudgetScope.Application, b.ApplicationId!.Value, b.AppName ?? "", b.LimitUsd, b.Mode == BudgetMode.Hard, b.WarnAtPct)));
    }

    // the hash is filtered before the projection: EF Core cannot translate a filter on a member of a constructed record
    public async Task<KeyGrant?> FindKeyAsync(string hash, DateTimeOffset now, CancellationToken ct) =>
        (await Grants(now, hash).FirstOrDefaultAsync(ct))?.Grant;

    private IQueryable<HashedGrant> Grants(DateTimeOffset now, string? hash = null) =>
        db.VirtualKeys.AsNoTracking()
            .Where(k => k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now))
            .Where(k => hash == null || k.KeyHash == hash)
            .Select(k => new HashedGrant(k.KeyHash, new KeyGrant(k.Id, k.KeyPrefix, k.ApplicationId, k.Application!.Name,
                k.Application.TeamId, k.Application.PolicyId, k.ExpiresAt)));

    private sealed record HashedGrant(string Hash, KeyGrant Grant);
}
