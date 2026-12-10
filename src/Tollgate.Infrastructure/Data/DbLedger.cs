using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tollgate.Accounting;
using Tollgate.Admission;
using Tollgate.Core.Model;

namespace Tollgate.Infrastructure.Data;

/// <summary>
/// Writes ledger batches with the application role, which may only insert into requests, guardrail_events and audit_events (D-05). One batch
/// is one transaction. If a batch was committed but the acknowledgement was lost, the retry hits the primary key: the rows
/// are then written one by one and the duplicates skipped, so a retry never loses or doubles a row.
/// </summary>
public sealed class DbLedgerSink(TollgateDbContext db, ILogger<DbLedgerSink> logger) : ILedgerSink
{
    public async Task WriteAsync(LedgerBatch batch, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Requests.AddRange(batch.Requests);
            db.GuardrailEvents.AddRange(batch.GuardrailEvents);
            db.AuditEvents.AddRange(batch.Events);
            await db.SaveChangesAsync(ct);
            await MarkKeysUsedAsync(batch.KeysUsed, ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            logger.LogWarning("Ledger batch partly written before; writing its {Count} items one by one", batch.Requests.Count + batch.GuardrailEvents.Count + batch.Events.Count);
            foreach (var item in batch.Requests.Cast<object>().Concat(batch.GuardrailEvents).Concat(batch.Events))
            {
                db.Add(item);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException one) when (one.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { }
                db.ChangeTracker.Clear();
            }
            await MarkKeysUsedAsync(batch.KeysUsed, ct);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task MarkKeysUsedAsync(IReadOnlyDictionary<Guid, DateTimeOffset> keys, CancellationToken ct)
    {
        foreach (var (id, at) in keys)
            await db.VirtualKeys.Where(k => k.Id == id && (k.LastUsedAt == null || k.LastUsedAt < at))
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, at), ct);
    }
}

/// <summary>The month's spend by team and application, and the budget warnings already recorded, rebuilt from the ledger.</summary>
public sealed class DbSpendSource(TollgateDbContext db) : ISpendSource
{
    public async Task<SpendTotals> LoadAsync(DateTimeOffset periodStart, CancellationToken ct)
    {
        var rows = db.Requests.AsNoTracking().Where(r => r.CreatedAt >= periodStart && r.CostUsd > 0);
        var byTeam = await rows.Where(r => r.TeamId != null).GroupBy(r => r.TeamId!.Value)
            .Select(g => new { g.Key, Spent = g.Sum(r => r.CostUsd) }).ToDictionaryAsync(x => x.Key, x => x.Spent, ct);
        var byApp = await rows.Where(r => r.ApplicationId != null).GroupBy(r => r.ApplicationId!.Value)
            .Select(g => new { g.Key, Spent = g.Sum(r => r.CostUsd) }).ToDictionaryAsync(x => x.Key, x => x.Spent, ct);

        var warnings = await db.AuditEvents.AsNoTracking()
            .Where(a => a.Action == AuditActions.BudgetWarning && a.CreatedAt >= periodStart && a.TargetId != null)
            .Select(a => new { BudgetId = a.TargetId!.Value, a.After }).ToListAsync(ct);
        var warned = new HashSet<(Guid, int)>();
        foreach (var w in warnings)
        {
            if (w.After is null) continue;
            using var doc = JsonDocument.Parse(w.After);
            if (doc.RootElement.TryGetProperty("thresholdPct", out var pct) && pct.TryGetInt32(out var p)) warned.Add((w.BudgetId, p));
        }
        return new SpendTotals(byTeam, byApp, warned);
    }
}
