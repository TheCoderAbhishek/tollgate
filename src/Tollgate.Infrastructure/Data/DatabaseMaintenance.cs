using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tollgate.Infrastructure.Data;

/// <summary>
/// Work that needs the owner role of the database, run as its own step before the gateway takes traffic
/// (PRD section 19, delivery pipeline): migrations, monthly ledger partitions, and the privileges of the application role.
/// The gateway itself connects as the application role, which may only read and append to the ledger and audit tables.
/// </summary>
public sealed partial class DatabaseMaintenance(TollgateDbContext db, ILogger<DatabaseMaintenance> logger)
{
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        await db.Database.MigrateAsync(ct);
        logger.LogInformation("Database schema is current ({Count} migration(s) applied)", pending.Count);
    }

    /// <summary>
    /// Creates the partitions of the ledger for this month and the next <paramref name="monthsAhead"/> months. Rows outside
    /// every partition land in requests_default, so an insert never fails because this step was late.
    /// </summary>
    public async Task EnsureLedgerPartitionsAsync(DateTimeOffset now, int monthsAhead = 2, CancellationToken ct = default)
    {
        var first = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i <= monthsAhead; i++)
        {
            var from = first.AddMonths(i);
            var to = from.AddMonths(1);
            var name = $"requests_y{from:yyyy}m{from:MM}";
            var sql = $"CREATE TABLE IF NOT EXISTS {name} PARTITION OF requests FOR VALUES FROM ('{from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}') TO ('{to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}')";
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
            {
                // the default partition already holds rows of that month; they stay there and remain queryable
                logger.LogWarning("Ledger partition {Partition} not created: requests_default already holds rows of that month", name);
            }
        }
    }

    /// <summary>
    /// Empties every table of the schema except the migration history and the benchmark runs, so that the demonstration
    /// seed runs again (the nightly reset of PRD section 19.1). Only for a demonstration database: the caller checks.
    /// </summary>
    public async Task ResetDemonstrationDataAsync(CancellationToken ct = default)
    {
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT c.relname AS "Value" FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p') AND NOT c.relispartition
              AND c.relname NOT IN ('__ef_migrations_history', 'benchmark_runs')
            """).ToListAsync(ct);
        if (tables.Count == 0) return;
        if (tables.Any(t => !Identifier().IsMatch(t))) throw new InvalidOperationException("Unexpected table name in the schema.");
        var sql = $"TRUNCATE TABLE {string.Join(", ", tables.Select(t => $"\"{t}\""))} CASCADE"; // names checked above
        await db.Database.ExecuteSqlRawAsync(sql, ct);
        logger.LogWarning("Demonstration data deleted from {Count} tables for the nightly reset", tables.Count);
    }

    /// <summary>
    /// Grants the application role what it needs and nothing more: full access to the policy tables, and only SELECT and
    /// INSERT on the ledger, guardrail events, audit events and benchmark runs (PRD section 13, constraints). Idempotent.
    /// </summary>
    public async Task GrantApplicationRoleAsync(string role, CancellationToken ct = default)
    {
        if (!Identifier().IsMatch(role)) throw new ArgumentException($"'{role}' is not a valid role name.", nameof(role));
        var exists = await db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = {role}) AS \"Value\"").SingleAsync(ct);
        if (!exists)
        {
            logger.LogWarning("Database role {Role} does not exist; the gateway will need the owner role. Create it with deploy/postgres/initdb.", role);
            return;
        }

        var tables = db.Model.GetEntityTypes().Select(t => t.GetTableName()!).Distinct().ToList();
        var appendOnly = tables.Where(TollgateDbContext.AppendOnlyTables.Contains).ToList();
        var writable = tables.Except(appendOnly).ToList();
        var sql = $"""
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON {string.Join(", ", writable)} TO {role};
            REVOKE UPDATE, DELETE, TRUNCATE ON {string.Join(", ", appendOnly)} FROM {role};
            GRANT SELECT, INSERT ON {string.Join(", ", appendOnly)} TO {role};
            """;
        await db.Database.ExecuteSqlRawAsync(sql, ct);
        logger.LogInformation("Privileges of {Role} set: {Writable} writable, {AppendOnly} append-only", role, writable.Count, appendOnly.Count);
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();
}
