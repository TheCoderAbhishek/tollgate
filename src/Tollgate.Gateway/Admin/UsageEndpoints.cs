using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

/// <summary>The usage report of FR-AC-04. Money is a string with 6 decimal places, as in the ledger.</summary>
public sealed record UsageSummary(DateOnly From, DateOnly To, string GroupBy, string Currency, IReadOnlyList<Dictionary<string, object?>> Items, UsageTotals Totals);
public sealed record UsageTotals(long Requests, long Completed, long Rejected, long InputTokens, long OutputTokens, string CostUsd);

/// <summary>
/// Spend and tokens by team, application, model or day for a period of whole UTC days (PRD section 14: GET /usage/summary,
/// all roles). Read from the ledger, so rows still in the write buffer (at most a second or two) are not yet included.
/// "rejected" counts the requests the gateway refused itself, before any provider was called.
/// </summary>
public static class UsageEndpoints
{
    private const int MaxDays = 366;

    // fixed SQL per grouping: the query string never contains client input
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["team"] = "team_id::text",
        ["application"] = "application_id::text",
        ["model"] = "provider || '/' || model",
        ["day"] = "to_char(created_at AT TIME ZONE 'UTC', 'YYYY-MM-DD')",
    };

    public static void MapUsage(this RouteGroupBuilder admin)
    {
        admin.MapGroup("/usage").WithTags("Usage").MapGet("/summary", SummaryAsync)
            .RequireAuthorization(Capabilities.View).WithSummary("Spend and tokens by team, application, model or day")
            .ProducesValidationProblem();
    }

    private static async Task<IResult> SummaryAsync(string? groupBy, DateOnly? from, DateOnly? to, TollgateDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var group = groupBy ?? "team";
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        var end = to ?? today;
        if (!Keys.TryGetValue(group, out var key)) return AdminResults.Invalid("groupBy", "One of team, application, model, day.");
        if (end < start) return AdminResults.Invalid("to", "The end of the period is before its start.");
        if (end.DayNumber - start.DayNumber >= MaxDays) return AdminResults.Invalid("from", $"A period of at most {MaxDays} days.");

        var rows = await QueryAsync(db, key, Utc(start), Utc(end.AddDays(1)), ct);

        var teams = await db.Teams.AsNoTracking().ToDictionaryAsync(t => t.Id.ToString(), t => t.Name, ct);
        var apps = await db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id.ToString(), a => new { a.Name, a.TeamId }, ct);
        var budgets = await db.Budgets.AsNoTracking().ToListAsync(ct);
        var teamBudgets = budgets.Where(b => b.TeamId != null).ToDictionary(b => b.TeamId!.Value.ToString(), b => b.LimitUsd);
        var appBudgets = budgets.Where(b => b.ApplicationId != null).ToDictionary(b => b.ApplicationId!.Value.ToString(), b => b.LimitUsd);

        var items = rows.Select(r =>
        {
            var item = new Dictionary<string, object?>();
            switch (group)
            {
                case "team":
                    item["teamId"] = r.Key;
                    item["team"] = r.Key is null ? null : teams.GetValueOrDefault(r.Key);
                    break;
                case "application":
                    item["applicationId"] = r.Key;
                    item["application"] = r.Key is null ? null : apps.GetValueOrDefault(r.Key)?.Name;
                    item["team"] = r.Key is not null && apps.TryGetValue(r.Key, out var a) ? teams.GetValueOrDefault(a.TeamId.ToString()) : null;
                    break;
                case "model":
                    item["model"] = r.Key; // provider/model that answered; null for requests that reached no provider
                    break;
                default:
                    item["day"] = r.Key;
                    break;
            }
            item["requests"] = r.Requests;
            item["completed"] = r.Completed;
            item["rejected"] = r.Rejected;
            item["inputTokens"] = r.InputTokens;
            item["outputTokens"] = r.OutputTokens;
            item["costUsd"] = Pricing.Format(r.CostUsd);
            if (group is "team" or "application")
            {
                var limits = group == "team" ? teamBudgets : appBudgets;
                item["budgetUsd"] = r.Key is not null && limits.TryGetValue(r.Key, out var limit) ? BillingPeriod.Usd(limit, 2) : null;
            }
            return item;
        }).ToList();

        var totals = new UsageTotals(rows.Sum(r => r.Requests), rows.Sum(r => r.Completed), rows.Sum(r => r.Rejected),
            rows.Sum(r => r.InputTokens), rows.Sum(r => r.OutputTokens), Pricing.Format(rows.Sum(r => r.CostUsd)));
        return Results.Ok(new UsageSummary(start, end, group, "USD", items, totals));
    }

    private sealed record Row(string? Key, long Requests, long Completed, long Rejected, long InputTokens, long OutputTokens, decimal CostUsd);

    private static async Task<List<Row>> QueryAsync(TollgateDbContext db, string key, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) await connection.OpenAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand($"""
                SELECT {key} AS key,
                       count(*) AS requests,
                       count(*) FILTER (WHERE outcome = @completed) AS completed,
                       count(*) FILTER (WHERE outcome = ANY(@refused)) AS rejected,
                       coalesce(sum(input_tokens), 0)::bigint AS input_tokens,
                       coalesce(sum(output_tokens), 0)::bigint AS output_tokens,
                       coalesce(sum(cost_usd), 0) AS cost_usd
                FROM requests
                WHERE created_at >= @from AND created_at < @until
                GROUP BY 1
                ORDER BY 7 DESC, 1
                """, connection);
            cmd.Parameters.AddWithValue("completed", Outcomes.Completed);
            cmd.Parameters.AddWithValue("refused", Outcomes.Refused.ToArray());
            cmd.Parameters.AddWithValue("from", from);
            cmd.Parameters.AddWithValue("until", until);
            var rows = new List<Row>();
            await using DbDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new Row(r.IsDBNull(0) ? null : r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetDecimal(6)));
            return rows;
        }
        finally
        {
            if (opened) await connection.CloseAsync();
        }
    }

    private static DateTimeOffset Utc(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
