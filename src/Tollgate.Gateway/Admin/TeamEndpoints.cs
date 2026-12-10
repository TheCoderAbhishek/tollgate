using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record CreateTeamRequest(string? Name, string? CostCentre);
public sealed record TeamView(Guid Id, string Name, string? CostCentre, int Applications, DateTimeOffset CreatedAt);

/// <summary>Teams: the cost centres that own applications and budgets (FR-AD-02).</summary>
public static class TeamEndpoints
{
    public static void MapTeams(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/teams").WithTags("Teams");

        g.MapGet("/", async (int? page, int? pageSize, TollgateDbContext db, CancellationToken ct) =>
        {
            var p = Paging.From(page, pageSize);
            var q = db.Teams.AsNoTracking().OrderBy(t => t.Name);
            var items = await q.Skip(p.Skip).Take(p.PageSize)
                .Select(t => new TeamView(t.Id, t.Name, t.CostCentre, t.Applications.Count, t.CreatedAt)).ToListAsync(ct);
            return Results.Ok(new PagedList<TeamView>(items, p.Page, p.PageSize, await q.CountAsync(ct)));
        }).RequireAuthorization(Capabilities.View).WithSummary("List teams");

        g.MapPost("/", async (CreateTeamRequest body, TollgateDbContext db, AuditTrail audit, TimeProvider clock, CancellationToken ct) =>
        {
            var name = body.Name?.Trim() ?? "";
            var centre = string.IsNullOrWhiteSpace(body.CostCentre) ? null : body.CostCentre.Trim();
            var errors = new Dictionary<string, string[]>();
            if (name.Length is 0 or > 80) errors["name"] = ["A name of 1 to 80 characters is required."];
            if (centre is { Length: > 40 }) errors["costCentre"] = ["At most 40 characters."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);
            if (await db.Teams.AnyAsync(t => t.Name == name, ct)) return AdminResults.Conflict($"A team named '{name}' already exists.");

            var team = new Team { Name = name, CostCentre = centre, CreatedAt = clock.GetUtcNow() };
            db.Teams.Add(team);
            audit.Record(db, AuditActions.TeamCreated, "team", team.Id, team.Name, after: new { team.Name, team.CostCentre });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation()) { return AdminResults.Conflict($"A team named '{name}' already exists."); }
            return Results.Created($"/admin/v1/teams/{team.Id}", new TeamView(team.Id, team.Name, team.CostCentre, 0, team.CreatedAt));
        }).RequireAuthorization(Capabilities.ManageApplications).WithSummary("Create a team")
          .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
    }
}
