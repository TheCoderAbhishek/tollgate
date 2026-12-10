using System.Text.Json;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.Infrastructure.Data;

namespace Tollgate.UnitTests;

/// <summary>The synthetic month-to-date history of the demonstration (Demo:History).</summary>
public class DemoHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    private static (List<DemoHistory.SeededApplication> Apps, DemoHistory.Result Result) Generate(DateTimeOffset now)
    {
        var team = new Team { Name = "Team", CreatedAt = now };
        Policy P(string name, bool excerpt, GuardrailMode injection) => new()
        {
            Name = name, StoreExcerpt = excerpt, UpdatedAt = now,
            Guardrails = GuardrailSettings.Default() with { Injection = new InjectionSettings { Mode = injection } },
        };
        var plain = P("default", false, GuardrailMode.Shadow);
        var support = P("support-default", true, GuardrailMode.Shadow);
        var strict = P("doc-agent-strict", false, GuardrailMode.Enforce);
        DemoHistory.SeededApplication App(string name, Policy policy, decimal budget) => new(
            new Application { Name = name, TeamId = team.Id, PolicyId = policy.Id, CreatedAt = now }, policy,
            new VirtualKey { Name = "prod", KeyHash = "h", KeyPrefix = "tg_x", CreatedAt = now }, budget, BudgetMode.Hard);
        var apps = new List<DemoHistory.SeededApplication>
        {
            App("nightly-batch", plain, 500m), App("support-assistant", support, 2000m), App("doc-agent", strict, 1500m), App("route-planner", plain, 400m),
        };
        return (apps, DemoHistory.Generate(apps, now));
    }

    [Fact]
    public void Each_application_spends_the_share_of_its_budget_the_design_shows()
    {
        var (apps, result) = Generate(Now);
        decimal Spent(string name) => result.Requests.Where(r => r.ApplicationId == apps.Single(a => a.Application.Name == name).Application.Id).Sum(r => r.CostUsd);
        Assert.InRange(Spent("support-assistant"), 1719m, 1721m);   // 86% of $2,000
        Assert.InRange(Spent("doc-agent"), 884m, 886m);              // 59% of $1,500
        Assert.InRange(Spent("route-planner"), 47.5m, 48.5m);        // 12% of $400
        Assert.True(Spent("nightly-batch") >= 500m);                 // its hard budget is spent
    }

    [Fact]
    public void Rows_are_priced_like_real_ones_and_lie_in_the_month_before_now()
    {
        var (_, result) = Generate(Now);
        var price = new ModelPriceView(DemoSeeder.SimulatedProvider, DemoHistory.Model, DemoHistory.Price.Input, DemoHistory.Price.Output, DateTimeOffset.MinValue);
        foreach (var r in result.Requests)
        {
            Assert.InRange(r.CreatedAt, BillingPeriod.StartOf(Now), Now);
            Assert.Equal(Pricing.Cost(new TokenUsage(r.InputTokens, r.OutputTokens), price), r.CostUsd);
            Assert.True(r.Outcome == Outcomes.Completed || r.CostUsd == 0);
            if (r.Outcome == Outcomes.Completed)
                Assert.Equal("served", JsonDocument.Parse(r.Attempts!).RootElement[0].GetProperty("result").GetString());
        }
        Assert.InRange(result.Requests.Count, 2_000, 40_000);
        Assert.Equal(12, result.Requests.Count(r => r.Outcome == Outcomes.BudgetExceeded));
    }

    [Fact]
    public void Excerpts_only_where_the_policy_stores_them_and_each_matches_its_event()
    {
        var (apps, result) = Generate(Now);
        var support = apps.Single(a => a.Application.Name == "support-assistant").Application.Id;
        Assert.All(result.Requests.Where(r => r.Excerpt is not null), r => Assert.Equal(support, r.ApplicationId));
        var pii = result.Events.Where(e => e.Guardrail == GuardrailNames.Pii).ToDictionary(e => e.RequestId);
        foreach (var r in result.Requests.Where(r => r.Excerpt is not null))
        {
            var placeholders = System.Text.RegularExpressions.Regex.Matches(r.Excerpt!, "<([A-Z]+)_1>").Select(m => m.Groups[1].Value).ToList();
            if (placeholders.Count == 0) { Assert.False(pii.ContainsKey(r.Id)); continue; }
            var entities = JsonDocument.Parse(pii[r.Id].Details!).RootElement.GetProperty("entities");
            Assert.All(placeholders, p => Assert.Equal(1, entities.GetProperty(p).GetInt32()));
        }
        // the strict policy enforces injection: its flags are blocks, with no cost
        var blocked = result.Requests.Where(r => r.Outcome == Outcomes.Blocked).ToList();
        Assert.NotEmpty(blocked);
        Assert.All(blocked, r => Assert.Equal(apps.Single(a => a.Application.Name == "doc-agent").Application.Id, r.ApplicationId));
    }

    [Fact]
    public void The_first_hours_of_a_month_still_get_history()
    {
        var early = new DateTimeOffset(2026, 12, 1, 0, 30, 0, TimeSpan.Zero);
        var (_, result) = Generate(early);
        Assert.NotEmpty(result.Requests);
        Assert.All(result.Requests, r => Assert.InRange(r.CreatedAt, BillingPeriod.StartOf(early), early));
    }
}
