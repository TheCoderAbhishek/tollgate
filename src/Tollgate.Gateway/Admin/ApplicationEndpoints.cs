using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record CreateApplicationRequest(string? Name, Guid? TeamId, Guid? PolicyId, string? Description);
public sealed record NamedRef(Guid Id, string Name);
public sealed record ApplicationView(Guid Id, string Name, string? Description, NamedRef Team, NamedRef Policy, int ActiveKeys, DateTimeOffset CreatedAt);

/// <summary>Applications: a service, job or agent that calls models. Each belongs to exactly one team (FR-KY-04).</summary>
public static partial class ApplicationEndpoints
{
    public const string DefaultPolicy = "default";

    public static void MapApplications(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/applications").WithTags("Applications");

        g.MapGet("/", async (Guid? teamId, int? page, int? pageSize, TollgateDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var p = Paging.From(page, pageSize);
            var q = db.Applications.AsNoTracking().Where(a => teamId == null || a.TeamId == teamId).OrderBy(a => a.Name);
            var items = await Project(q.Skip(p.Skip).Take(p.PageSize), clock.GetUtcNow()).ToListAsync(ct);
            return Results.Ok(new PagedList<ApplicationView>(items, p.Page, p.PageSize, await q.CountAsync(ct)));
        }).RequireAuthorization(Capabilities.View).WithSummary("List applications");

        g.MapGet("/{id:guid}", async (Guid id, TollgateDbContext db, TimeProvider clock, CancellationToken ct) =>
            await Project(db.Applications.AsNoTracking().Where(a => a.Id == id), clock.GetUtcNow()).SingleOrDefaultAsync(ct) is { } view
                ? Results.Ok(view)
                : AdminResults.NotFound("The application"))
          .RequireAuthorization(Capabilities.View).WithSummary("Read one application");

        g.MapPost("/", async (CreateApplicationRequest body, TollgateDbContext db, AuditTrail audit, TimeProvider clock, CancellationToken ct) =>
        {
            var name = body.Name?.Trim() ?? "";
            var description = string.IsNullOrWhiteSpace(body.Description) ? null : body.Description.Trim();
            var errors = new Dictionary<string, string[]>();
            if (!Slug().IsMatch(name)) errors["name"] = ["Use 1 to 63 lower-case letters, digits and hyphens, starting and ending with a letter or digit, for example support-assistant."];
            if (description is { Length: > 500 }) errors["description"] = ["At most 500 characters."];
            var team = body.TeamId is { } tid ? await db.Teams.SingleOrDefaultAsync(t => t.Id == tid, ct) : null;
            if (team is null) errors["teamId"] = [body.TeamId is null ? "A team is required." : "No team has this id."];
            var policy = body.PolicyId is { } pid
                ? await db.Policies.SingleOrDefaultAsync(x => x.Id == pid, ct)
                : await db.Policies.SingleOrDefaultAsync(x => x.Name == DefaultPolicy, ct);
            if (policy is null) errors["policyId"] = [body.PolicyId is null ? "No policy given and no policy named 'default' exists." : "No policy has this id."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);
            if (await db.Applications.AnyAsync(a => a.Name == name, ct)) return AdminResults.Conflict($"An application named '{name}' already exists.");

            var app = new Application { Name = name, Description = description, TeamId = team!.Id, PolicyId = policy!.Id, CreatedAt = clock.GetUtcNow() };
            db.Applications.Add(app);
            audit.Record(db, AuditActions.ApplicationCreated, "application", app.Id, app.Name,
                after: new { app.Name, team = team.Name, policy = policy.Name, app.Description });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation()) { return AdminResults.Conflict($"An application named '{name}' already exists."); }
            return Results.Created($"/admin/v1/applications/{app.Id}",
                new ApplicationView(app.Id, app.Name, app.Description, new NamedRef(team.Id, team.Name), new NamedRef(policy.Id, policy.Name), 0, app.CreatedAt));
        }).RequireAuthorization(Capabilities.ManageApplications).WithSummary("Create an application")
          .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static IQueryable<ApplicationView> Project(IQueryable<Application> q, DateTimeOffset now) =>
        q.Select(a => new ApplicationView(a.Id, a.Name, a.Description, new NamedRef(a.Team!.Id, a.Team.Name), new NamedRef(a.Policy!.Id, a.Policy.Name),
            a.Keys.Count(k => k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now)), a.CreatedAt));

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex Slug();
}
