using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;

namespace Tollgate.Infrastructure.Data;

/// <summary>
/// Synthetic traffic for the current month to date, so the console has something to show on first start (Demo:History).
/// Each seeded application spends the share of its budget the console design shows; nightly-batch reaches its hard budget,
/// so its calls are refused with 402 from the start. Rows are priced like real ones (tokens times the seeded price of the
/// history model), and the gateway rebuilds its budget totals from them at start-up as it would from real traffic.
/// </summary>
/// <remarks>
/// History rows use the model <see cref="Model"/> of the simulated provider, which has a price but no route, so live calls
/// never use it. Excerpts are stored only for applications whose policy stores them (PRD open question Q-06), and they are
/// written with placeholders, as the guardrails would leave them. Generation is deterministic for a given start time.
/// </remarks>
public static class DemoHistory
{
    public const string Model = "fake-large";
    /// <summary>The price of the history model, per million tokens (input, output).</summary>
    public static readonly (decimal Input, decimal Output) Price = (15.00m, 75.00m);

    /// <summary>Share of its monthly budget each seeded application has spent, as in the console design (S-03).</summary>
    private static readonly Dictionary<string, (decimal Pct, int AvgInput, string Alias)> Profiles = new(StringComparer.Ordinal)
    {
        ["nightly-batch"] = (100.2m, 40_000, "chat-default"),
        ["support-assistant"] = (86m, 24_000, "chat-large"),
        ["email-drafter"] = (82m, 9_000, "chat-default"),
        ["search-rerank"] = (70m, 12_000, "chat-default"),
        ["doc-agent"] = (59m, 30_000, "chat-default"),
        ["payments-reconciler"] = (53m, 28_000, "chat-large"),
        ["fraud-notes"] = (53m, 26_000, "chat-default"),
        ["invoice-summariser"] = (21m, 8_000, "chat-large"),
        ["route-planner"] = (12m, 5_000, "chat-default"),
    };

    /// <summary>Redacted excerpts, each with the placeholders it holds, so its guardrail event matches it.</summary>
    private static readonly (string Text, Dictionary<string, int>? Entities)[] Excerpts =
    [
        ("Customer <PERSON_1> asks where order 48213 is; the tracking page has not changed since Monday. Draft a reply.", new() { ["PERSON"] = 1 }),
        ("Write a short apology to <EMAIL_1> about the late delivery and offer a refund of the shipping fee.", new() { ["EMAIL"] = 1 }),
        ("Summarise this ticket thread for the next agent: the printer driver fails after the latest update.", null),
        ("The customer at <PHONE_1> wants to change the delivery address to the office. What should I check first?", new() { ["PHONE"] = 1 }),
        ("Explain the return policy for opened items in plain language, in under 80 words.", null),
        ("Draft a delivery delay email for order 99120; the courier reports a missed collection.", null),
    ];

    public sealed record SeededApplication(Application Application, Policy Policy, VirtualKey Key, decimal BudgetUsd, BudgetMode Mode);

    public sealed record Result(List<RequestRecord> Requests, List<GuardrailEvent> Events, List<AuditEvent> Audit);

    public static Result Generate(IReadOnlyList<SeededApplication> apps, DateTimeOffset now)
    {
        var random = new Random(unchecked((int)(now.ToUnixTimeSeconds() / 86_400)));
        var periodStart = BillingPeriod.StartOf(now);
        // the month so far; in its first minutes the history is crowded into them, never into the month before
        var start = periodStart;
        var end = now.AddMinutes(-2) > start ? now.AddMinutes(-2) : now;
        var price = new ModelPriceView(DemoSeeder.SimulatedProvider, Model, Price.Input, Price.Output, DateTimeOffset.MinValue);

        var requests = new List<RequestRecord>();
        var events = new List<GuardrailEvent>();
        var audit = new List<AuditEvent>();
        foreach (var seeded in apps)
        {
            if (!Profiles.TryGetValue(seeded.Application.Name, out var profile)) continue;
            var app = seeded.Application;
            var isBatch = app.Name == "nightly-batch";
            var target = Math.Round(seeded.BudgetUsd * profile.Pct / 100m, 2);
            var avgCost = Pricing.Cost(new TokenUsage(profile.AvgInput, profile.AvgInput / 8), price);
            var count = (int)Math.Ceiling(target / avgCost * 1.03m) + 3; // a few calls are refused or blocked and cost nothing
            // the night job ran out of budget before its last calls, which are refused (the last 90 minutes)
            var last = isBatch ? Max(end - TimeSpan.FromMinutes(90), start + (end - start) / 2) : end;
            var times = Enumerable.Range(0, count).Select(_ => start + (last - start) * random.NextDouble()).Order().ToList();
            var injection = seeded.Policy.Guardrails.Injection;
            var billed = new List<RequestRecord>();

            foreach (var at in times)
            {
                var row = Row(Guid.CreateVersion7(at), at, app, seeded.Key, profile.Alias);
                requests.Add(row);
                if (random.NextDouble() < 0.008)
                {
                    Refused(row, Outcomes.RateLimited, 429);
                    continue;
                }

                var input = (int)(profile.AvgInput * (0.4 + 1.2 * random.NextDouble()));
                row.PromptChars = input * 4;
                row.PromptHash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                row.AdmitMs = random.Next(0, 2);
                row.GuardMs = random.Next(6, 38);
                // guardrails: replaced personal data and credentials, injection flags or blocks by mode
                Dictionary<string, int>? replaced = null;
                if (seeded.Policy.StoreExcerpt)
                {
                    var (text, entities) = Excerpts[random.Next(Excerpts.Length)];
                    row.Excerpt = text;
                    replaced = entities;
                }
                else if (random.NextDouble() < 0.05)
                    replaced = random.NextDouble() < 0.6 ? new() { ["EMAIL"] = 1 } : new() { ["PERSON"] = 1, ["PHONE"] = 1 };
                if (replaced is not null)
                    events.Add(Event(row, GuardrailNames.Pii, "replaced", "enforce", null, null, new { entities = replaced }));
                if (random.NextDouble() < 0.004)
                    events.Add(Event(row, GuardrailNames.Secrets, "replaced", "enforce", null, null,
                        new { entities = new Dictionary<string, int> { ["SECRET"] = 1 }, kinds = new Dictionary<string, int> { ["openai_key"] = 1 } }));
                if (injection.Mode != GuardrailMode.Off && random.NextDouble() < 0.012)
                {
                    var score = Math.Round(injection.Threshold + (0.995m - injection.Threshold) * (decimal)random.NextDouble(), 3);
                    var enforce = injection.Mode == GuardrailMode.Enforce;
                    events.Add(Event(row, GuardrailNames.Injection, enforce ? "blocked" : "flagged", enforce ? "enforce" : "shadow", score, injection.Threshold, null));
                    if (enforce)
                    {
                        row.Outcome = Outcomes.Blocked;
                        row.HttpStatus = 400;
                        row.LatencyMs = row.GuardMs.Value + 1;
                        continue;
                    }
                }
                row.InputTokens = input;
                row.OutputTokens = Math.Max(16, (int)(input / 8.0 * (0.5 + random.NextDouble())));
                billed.Add(row);
            }

            // scale the tokens so the month's spend is the share of the budget the design shows
            var raw = billed.Sum(r => Pricing.Cost(new TokenUsage(r.InputTokens, r.OutputTokens), price));
            var factor = raw > 0 ? (double)(target / raw) : 1;
            var spent = 0m;
            var warned = new HashSet<int>();
            foreach (var row in billed)
            {
                row.InputTokens = Math.Max(1, (int)Math.Round(row.InputTokens * factor));
                row.OutputTokens = Math.Max(1, (int)Math.Round(row.OutputTokens * factor));
                row.CostUsd = Pricing.Cost(new TokenUsage(row.InputTokens, row.OutputTokens), price);
                var upstream = 350 + (int)(row.OutputTokens * (0.8 + random.NextDouble()));
                row.Provider = DemoSeeder.SimulatedProvider;
                row.Model = Model;
                row.Outcome = Outcomes.Completed;
                row.HttpStatus = 200;
                row.UpstreamMs = upstream;
                row.TtfbMs = row.GuardMs + 2 + random.Next(180, 900);
                row.LatencyMs = upstream + row.GuardMs!.Value + 2 + random.Next(1, 6);
                var startMs = row.GuardMs.Value + 2;
                row.Attempts = JsonSerializer.Serialize(new[] { new { provider = DemoSeeder.SimulatedProvider, model = Model, result = "served", startMs, ms = upstream } });

                spent += row.CostUsd;
                foreach (var pct in new[] { 80, 100 })
                    if (spent * 100 >= seeded.BudgetUsd * pct && warned.Add(pct))
                        audit.Add(Warning(app, seeded, pct, spent, row.CreatedAt));
            }
            if (isBatch && spent < seeded.BudgetUsd && billed.Count > 0) // rounding: make sure the night job did spend its budget
            {
                var lastRow = billed[^1];
                lastRow.InputTokens += (int)Math.Ceiling((seeded.BudgetUsd - spent) / Price.Input * 1_000_000m) + 1;
                lastRow.CostUsd = Pricing.Cost(new TokenUsage(lastRow.InputTokens, lastRow.OutputTokens), price);
                spent = billed.Sum(r => r.CostUsd);
                if (warned.Add(100)) audit.Add(Warning(app, seeded, 100, spent, lastRow.CreatedAt));
            }
            if (isBatch)
                for (var i = 0; i < 12; i++)
                {
                    var at = Max(end - TimeSpan.FromMinutes(3 + i * 7), last + (end - last) * (i + 1) / 13.0);
                    var row = Row(Guid.CreateVersion7(at), at, app, seeded.Key, profile.Alias);
                    Refused(row, Outcomes.BudgetExceeded, 402);
                    requests.Add(row);
                }

            var lastUse = requests.Where(r => r.ApplicationId == app.Id).Select(r => (DateTimeOffset?)r.CreatedAt).Max();
            if (seeded.Key.RevokedAt is null) seeded.Key.LastUsedAt = lastUse;
        }
        return new Result(requests, events, audit);

        static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

        AuditEvent Warning(Application app, SeededApplication seeded, int pct, decimal spent, DateTimeOffset at) => new()
        {
            CreatedAt = at, ActorLabel = "system", Action = AuditActions.BudgetWarning, TargetType = "budget",
            TargetLabel = $"application {app.Name}",
            After = JsonSerializer.Serialize(new
            {
                thresholdPct = pct, spentUsd = BillingPeriod.Usd(spent, 6), limitUsd = BillingPeriod.Usd(seeded.BudgetUsd, 2),
                mode = seeded.Mode == BudgetMode.Hard ? "hard" : "soft", period = periodStart.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            }),
        };

        RequestRecord Row(Guid id, DateTimeOffset at, Application app, VirtualKey key, string alias) => new()
        {
            Id = id, CreatedAt = at, TeamId = app.TeamId, ApplicationId = app.Id, VirtualKeyId = key.Id, ModelAlias = alias,
            Outcome = Outcomes.Completed, TraceId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        };

        void Refused(RequestRecord row, string outcome, int status)
        {
            row.Outcome = outcome;
            row.HttpStatus = status;
            row.AdmitMs = 0;
            row.LatencyMs = random.Next(1, 3);
        }

        static GuardrailEvent Event(RequestRecord row, string guardrail, string action, string mode, decimal? score, decimal? threshold, object? details) => new()
        {
            CreatedAt = row.CreatedAt, RequestId = row.Id, TeamId = row.TeamId, ApplicationId = row.ApplicationId, Guardrail = guardrail,
            Action = action, Mode = mode, Score = score, Threshold = threshold,
            Details = details is null ? null : JsonSerializer.Serialize(details, TollgateDbContext.Json),
        };
    }
}
