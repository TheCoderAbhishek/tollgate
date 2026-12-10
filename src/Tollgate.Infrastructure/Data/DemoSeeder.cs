using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tollgate.Core.Keys;
using Tollgate.Core.Model;

namespace Tollgate.Infrastructure.Data;

/// <summary>
/// Demonstration data (FR-AD-06): the teams, applications, policies and budgets of the console design, the simulated
/// provider with its routes and prices, and one user per role. Runs once, on an empty database.
/// </summary>
/// <remarks>
/// Demonstration users sign in through the role picker of S-01. Their passwords are random and never shown, unless
/// Demo:UserPassword is configured. Seeded keys get random secrets that are discarded at once; the console shows only
/// their prefixes, as it would for real keys.
/// </remarks>
public sealed class DemoSeeder(TollgateDbContext db, TimeProvider clock, ILogger<DemoSeeder> logger)
{
    public const string SimulatedProvider = "simulated";
    public const string DemoDomain = "demo.tollgate.example";

    public static readonly (string Email, string Name, UserRole Role)[] DemoUsers =
    [
        ($"ananya.krishnan@{DemoDomain}", "Ananya Krishnan", UserRole.Administrator),
        ($"marcus.hill@{DemoDomain}", "Marcus Hill", UserRole.Finance),
        ($"lena.vogel@{DemoDomain}", "Lena Vogel", UserRole.Security),
    ];

    /// <param name="hashPassword">The password hasher of the host (ASP.NET Core Identity).</param>
    /// <param name="userPassword">Optional password for the demonstration users; random when null.</param>
    /// <param name="history">Also seed synthetic traffic for the month to date (<see cref="DemoHistory"/>).</param>
    public async Task<bool> SeedAsync(Func<string, string> hashPassword, string? userPassword, CancellationToken ct = default, bool history = false)
    {
        if (await db.Policies.AnyAsync(ct))
        {
            logger.LogInformation("Demonstration data already present; seed skipped");
            return false;
        }
        var now = clock.GetUtcNow();

        foreach (var (email, name, role) in DemoUsers)
        {
            var password = userPassword ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            db.Users.Add(new User { Email = email, DisplayName = name, Role = role, PasswordHash = hashPassword(password), IsDemo = true, CreatedAt = now, EmailVerifiedAt = now });
        }

        Policy P(string name, string description, int rpm, int tpm, int concurrent, int maxOut, string[] models, GuardrailMode injection = GuardrailMode.Shadow) => new()
        {
            Name = name, Description = description, RequestsPerMinute = rpm, TokensPerMinute = tpm, MaxConcurrent = concurrent, MaxOutputTokens = maxOut,
            AllowedModels = [.. models], UpdatedAt = now,
            Guardrails = GuardrailSettings.Default() with { Injection = new InjectionSettings { Mode = injection } },
        };
        var policies = new Dictionary<string, Policy>
        {
            ["default"] = P("default", "Defaults of the PRD: secrets and personal data enforced, injection in shadow mode.", 60, 40_000, 10, 2048, ["chat-default", "chat-large"]),
            ["support-default"] = P("support-default", "Customer-facing assistants.", 120, 80_000, 20, 2048, ["chat-default", "chat-large"]),
            ["doc-agent-strict"] = P("doc-agent-strict", "Agents that read untrusted documents: injection enforced.", 60, 40_000, 10, 2048, ["chat-default"], GuardrailMode.Enforce),
            ["batch-low"] = P("batch-low", "Night jobs with low limits.", 30, 20_000, 10, 1024, ["chat-default"]),
            ["search-high-volume"] = P("search-high-volume", "Short, frequent re-ranking calls.", 300, 120_000, 40, 1024, ["chat-default"]),
        };
        // the one seeded policy that stores redacted excerpts, to show them in the request view (PRD open question Q-06)
        policies["support-default"].StoreExcerpt = true;
        db.Policies.AddRange(policies.Values);

        var teams = new Dictionary<string, Team>();
        foreach (var (name, centre) in new[] { ("Payments", "CC-4100"), ("Support", "CC-2300"), ("Search", "CC-3200"), ("Data platform", "CC-5000"), ("Logistics", "CC-6100") })
            teams[name] = new Team { Name = name, CostCentre = centre, CreatedAt = now };
        db.Teams.AddRange(teams.Values);
        foreach (var (team, limit) in new[] { ("Payments", 6500m), ("Support", 4000m), ("Search", 2000m), ("Data platform", 1000m), ("Logistics", 1000m) })
            db.Budgets.Add(new Budget { TeamId = teams[team].Id, LimitUsd = limit, UpdatedAt = now });

        var apps = new (string Name, string Team, string Policy, decimal Budget, BudgetMode Mode, string Description)[]
        {
            ("nightly-batch", "Data platform", "batch-low", 500m, BudgetMode.Hard, "Nightly enrichment of product records."),
            ("support-assistant", "Support", "support-default", 2000m, BudgetMode.Hard, "Drafts answers for support agents."),
            ("email-drafter", "Logistics", "support-default", 800m, BudgetMode.Soft, "Drafts delivery emails."),
            ("search-rerank", "Search", "search-high-volume", 2000m, BudgetMode.Soft, "Re-ranks search results."),
            ("doc-agent", "Support", "doc-agent-strict", 1500m, BudgetMode.Hard, "Answers questions over uploaded documents."),
            ("payments-reconciler", "Payments", "default", 3000m, BudgetMode.Hard, "Explains reconciliation differences."),
            ("fraud-notes", "Payments", "doc-agent-strict", 2500m, BudgetMode.Hard, "Summarises fraud case notes."),
            ("invoice-summariser", "Payments", "default", 600m, BudgetMode.Hard, "Summarises supplier invoices."),
            ("route-planner", "Logistics", "default", 400m, BudgetMode.Hard, "Explains delivery route changes."),
        };
        var seeded = new List<DemoHistory.SeededApplication>();
        foreach (var a in apps)
        {
            var app = new Application { Name = a.Name, TeamId = teams[a.Team].Id, PolicyId = policies[a.Policy].Id, Description = a.Description, CreatedAt = now };
            db.Applications.Add(app);
            db.Budgets.Add(new Budget { ApplicationId = app.Id, LimitUsd = a.Budget, Mode = a.Mode, UpdatedAt = now });
            var issued = VirtualKeySecret.Issue(); // the secret is dropped here, as it would be after the creation dialog
            var key = new VirtualKey
            {
                ApplicationId = app.Id, Name = "prod", KeyHash = issued.Hash, KeyPrefix = issued.Prefix, CreatedAt = now,
                RevokedAt = a.Name == "route-planner" ? now : null,
            };
            db.VirtualKeys.Add(key);
            seeded.Add(new DemoHistory.SeededApplication(app, policies[a.Policy], key, a.Budget, a.Mode));
        }

        var simulated = new Provider { Name = SimulatedProvider, SecretRef = "Providers:simulated:ApiKey", CreatedAt = now };
        db.Providers.Add(simulated);
        db.ModelRoutes.AddRange(
            new ModelRoute { Alias = "chat-default", Position = 0, ProviderId = simulated.Id, Model = "fake-fast" },
            new ModelRoute { Alias = "chat-large", Position = 0, ProviderId = simulated.Id, Model = "fake-fast" },
            new ModelRoute { Alias = "chat-reasoning", Position = 0, ProviderId = simulated.Id, Model = "fake-slow" },
            new ModelRoute { Alias = "chat-reasoning", Position = 1, ProviderId = simulated.Id, Model = "fake-fast" });
        // prices of the PRD example (section 14): US$0.15 and US$0.60 per million tokens
        foreach (var model in new[] { "fake-fast", "fake-slow", "fake-echo" })
            db.ModelPrices.Add(new ModelPrice { ProviderId = simulated.Id, Model = model, InputPerMTok = 0.15m, OutputPerMTok = 0.60m, EffectiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) });

        var traffic = 0;
        if (history)
        {
            // the history model has a price but no route: only seeded rows use it
            db.ModelPrices.Add(new ModelPrice
            {
                ProviderId = simulated.Id, Model = DemoHistory.Model, InputPerMTok = DemoHistory.Price.Input, OutputPerMTok = DemoHistory.Price.Output,
                EffectiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            });
            var generated = DemoHistory.Generate(seeded, now);
            db.Requests.AddRange(generated.Requests);
            db.GuardrailEvents.AddRange(generated.Events);
            db.AuditEvents.AddRange(generated.Audit);
            traffic = generated.Requests.Count;
        }

        db.AuditEvents.Add(new AuditEvent
        {
            CreatedAt = now, ActorLabel = "system", Action = AuditActions.DemoSeeded, TargetType = "database",
            After = JsonSerializer.Serialize(new { teams = teams.Count, applications = apps.Length, policies = policies.Count, users = DemoUsers.Length }, TollgateDbContext.Json),
        });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Demonstration data seeded: {Teams} teams, {Apps} applications, {Users} users, {Requests} requests of history",
            teams.Count, apps.Length, DemoUsers.Length, traffic);
        return true;
    }
}
