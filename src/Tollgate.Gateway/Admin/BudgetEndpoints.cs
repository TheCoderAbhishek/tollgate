using Microsoft.EntityFrameworkCore;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record CreateBudgetRequest(Guid? TeamId, Guid? ApplicationId, decimal? LimitUsd, BudgetMode? Mode, int? WarnAtPct);
public sealed record SetBudgetRequest(decimal? LimitUsd, BudgetMode? Mode, int? WarnAtPct);

/// <summary>
/// A budget with its spend in the current month. Amounts are strings so no client turns them into floating point: limits
/// in cents, spend and reservations to 6 decimal places like the ledger.
/// </summary>
public sealed record BudgetItem(Guid Id, string Scope, Guid ScopeId, string ScopeName, string LimitUsd, BudgetMode Mode, int WarnAtPct,
    string SpentUsd, string ReservedUsd, decimal UsedPct, DateTimeOffset PeriodStart, DateTimeOffset ResetsAt, DateTimeOffset UpdatedAt);

/// <summary>
/// Monthly budgets of teams and applications (FR-LM-04, PRD section 14: GET and PUT /budgets/{id}). A change refreshes the
/// policy cache before the response, so the next request is admitted under the new limit. Spend comes from the gateway's
/// own totals, which include requests whose ledger rows are still in the write buffer.
/// </summary>
public static class BudgetEndpoints
{
    private const decimal MaxLimit = 9_999_999_999.99m;

    public static void MapBudgets(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/budgets").WithTags("Budgets").RequireAuthorization(Capabilities.ManageBudgets);

        g.MapGet("/", async (int? page, int? pageSize, TollgateDbContext db, BudgetTracker tracker, TimeProvider clock, CancellationToken ct) =>
        {
            var p = Paging.From(page, pageSize);
            var all = await Query(db).ToListAsync(ct);
            var items = all.Select(b => Item(b, tracker, clock.GetUtcNow()))
                .OrderBy(b => b.Scope, StringComparer.Ordinal).ThenBy(b => b.ScopeName, StringComparer.Ordinal).ToList();
            return Results.Ok(new PagedList<BudgetItem>(items.Skip(p.Skip).Take(p.PageSize).ToList(), p.Page, p.PageSize, items.Count));
        }).WithSummary("List budgets with their spend this month");

        g.MapGet("/{id:guid}", async (Guid id, TollgateDbContext db, BudgetTracker tracker, TimeProvider clock, CancellationToken ct) =>
            await Query(db).SingleOrDefaultAsync(b => b.Budget.Id == id, ct) is { } row
                ? Results.Ok(Item(row, tracker, clock.GetUtcNow()))
                : AdminResults.NotFound("The budget"))
          .WithSummary("Read a budget");

        g.MapPost("/", async (CreateBudgetRequest body, TollgateDbContext db, AuditTrail audit, PolicyCache cache, BudgetTracker tracker, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = Validate(body.LimitUsd, body.WarnAtPct, limitRequired: true);
            if ((body.TeamId is null) == (body.ApplicationId is null)) errors["scope"] = ["Set exactly one of teamId and applicationId."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);
            string label;
            if (body.TeamId is { } teamId)
            {
                if (await db.Teams.SingleOrDefaultAsync(t => t.Id == teamId, ct) is not { } team) return AdminResults.NotFound("The team");
                if (await db.Budgets.AnyAsync(b => b.TeamId == teamId, ct)) return AdminResults.Conflict("This team already has a budget. Change it with PUT.");
                label = $"team {team.Name}";
            }
            else
            {
                if (await db.Applications.SingleOrDefaultAsync(a => a.Id == body.ApplicationId, ct) is not { } app) return AdminResults.NotFound("The application");
                if (await db.Budgets.AnyAsync(b => b.ApplicationId == body.ApplicationId, ct)) return AdminResults.Conflict("This application already has a budget. Change it with PUT.");
                label = $"application {app.Name}";
            }
            var budget = new Budget
            {
                TeamId = body.TeamId, ApplicationId = body.ApplicationId, LimitUsd = body.LimitUsd!.Value,
                Mode = body.Mode ?? BudgetMode.Hard, WarnAtPct = body.WarnAtPct ?? 80, UpdatedAt = clock.GetUtcNow(),
            };
            db.Budgets.Add(budget);
            audit.Record(db, AuditActions.BudgetCreated, "budget", budget.Id, label,
                after: new { limitUsd = BillingPeriod.Usd(budget.LimitUsd, 2), budget.Mode, budget.WarnAtPct });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation()) { return AdminResults.Conflict("This scope already has a budget. Change it with PUT."); }
            await cache.RefreshAsync(ct);
            var row = await Query(db).SingleAsync(b => b.Budget.Id == budget.Id, ct);
            return Results.Created($"/admin/v1/budgets/{budget.Id}", Item(row, tracker, clock.GetUtcNow()));
        }).WithSummary("Create the budget of a team or an application")
          .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        g.MapPut("/{id:guid}", async (Guid id, SetBudgetRequest body, TollgateDbContext db, AuditTrail audit, PolicyCache cache, BudgetTracker tracker, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = Validate(body.LimitUsd, body.WarnAtPct, limitRequired: false);
            // an update with nothing in it (for example a limit that was not a number, sent as null) changes nothing and
            // must not be reported or audited as a change
            if (body.LimitUsd is null && body.Mode is null && body.WarnAtPct is null)
                errors["limitUsd"] = ["Send a new limit in US dollars, a mode or a warning percentage."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);
            if (await Query(db).SingleOrDefaultAsync(b => b.Budget.Id == id, ct) is not { } row) return AdminResults.NotFound("The budget");
            var budget = await db.Budgets.SingleAsync(b => b.Id == id, ct);
            var before = new { limitUsd = BillingPeriod.Usd(budget.LimitUsd, 2), budget.Mode, budget.WarnAtPct };
            budget.LimitUsd = body.LimitUsd ?? budget.LimitUsd;
            budget.Mode = body.Mode ?? budget.Mode;
            budget.WarnAtPct = body.WarnAtPct ?? budget.WarnAtPct;
            budget.UpdatedAt = clock.GetUtcNow();
            audit.Record(db, AuditActions.BudgetUpdated, "budget", budget.Id, $"{(budget.TeamId is null ? "application" : "team")} {row.ScopeName}",
                before: before, after: new { limitUsd = BillingPeriod.Usd(budget.LimitUsd, 2), budget.Mode, budget.WarnAtPct });
            await db.SaveChangesAsync(ct);
            await cache.RefreshAsync(ct); // the next request is admitted under the new limit
            return Results.Ok(Item(row with { Budget = budget }, tracker, clock.GetUtcNow()));
        }).WithSummary("Set the limit, mode or warning percentage of a budget")
          .ProducesValidationProblem();
    }

    private static Dictionary<string, string[]> Validate(decimal? limit, int? warnAt, bool limitRequired)
    {
        var errors = new Dictionary<string, string[]>();
        if (limit is null && limitRequired) errors["limitUsd"] = ["The monthly limit in US dollars is required."];
        if (limit is { } l && (l < 0 || l > MaxLimit || decimal.Round(l, 2) != l))
            errors["limitUsd"] = ["A limit from 0 to 9999999999.99 US dollars, in whole cents."];
        if (warnAt is { } w && (w < 1 || w > 100)) errors["warnAtPct"] = ["A percentage from 1 to 100."];
        return errors;
    }

    // member initialisation, not a constructor, so EF Core can still filter on the projection
    private sealed record BudgetRow
    {
        public required Budget Budget { get; init; }
        public required string ScopeName { get; init; }
    }

    private static IQueryable<BudgetRow> Query(TollgateDbContext db) =>
        from b in db.Budgets.AsNoTracking()
        join t in db.Teams on b.TeamId equals t.Id into teams
        from t in teams.DefaultIfEmpty()
        join a in db.Applications on b.ApplicationId equals a.Id into apps
        from a in apps.DefaultIfEmpty()
        select new BudgetRow { Budget = b, ScopeName = t != null ? t.Name : a != null ? a.Name : "" };

    private static BudgetItem Item(BudgetRow row, BudgetTracker tracker, DateTimeOffset now)
    {
        var b = row.Budget;
        var (scope, scopeId) = b.TeamId is { } team ? (BudgetScope.Team, team) : (BudgetScope.Application, b.ApplicationId!.Value);
        var (spent, reserved) = tracker.Current(scope, scopeId);
        var used = b.LimitUsd > 0 ? Math.Round(spent * 100 / b.LimitUsd, 1) : spent > 0 ? 100 : 0;
        return new BudgetItem(b.Id, scope == BudgetScope.Team ? "team" : "application", scopeId, row.ScopeName, BillingPeriod.Usd(b.LimitUsd, 2),
            b.Mode, b.WarnAtPct, BillingPeriod.Usd(spent, 6), BillingPeriod.Usd(reserved, 6), used,
            BillingPeriod.StartOf(now), BillingPeriod.NextStart(now), b.UpdatedAt);
    }
}
