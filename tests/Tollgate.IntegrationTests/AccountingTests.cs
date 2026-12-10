using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.FakeProvider;

namespace Tollgate.IntegrationTests;

internal static class Chats
{
    public const string Path = "/v1/chat/completions";

    public static Dictionary<string, object?> Body(string model, string user = "Hello there.", bool stream = false, bool includeUsage = false, int? maxTokens = null, bool system = true)
    {
        var messages = new List<object>();
        if (system) messages.Add(new { role = "system", content = "Be brief." });
        messages.Add(new { role = "user", content = user });
        var body = new Dictionary<string, object?> { ["model"] = model, ["messages"] = messages, ["stream"] = stream };
        if (includeUsage) body["stream_options"] = new { include_usage = true };
        if (maxTokens is { } m) body["max_tokens"] = m;
        return body;
    }

    /// <summary>"hi" with an output limit of 20 at the pricey provider: 1 + 20 tokens, so the reservation and the cost are both 0.021 USD.</summary>
    public static Dictionary<string, object?> Pricey(string alias = "pricey-chat") => Body(alias, "hi", maxTokens: 20, system: false);
    public const decimal PriceyCost = 0.021m;

    public static async Task<JsonNode> Json(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    public static string Header(HttpResponseMessage r, string name) => r.Headers.TryGetValues(name, out var v) ? v.Single() : "";
}

/// <summary>The ledger (FR-AC-01, FR-AC-02, FR-AC-06): a row for every request, with the tokens the provider reported.</summary>
[Collection(GatewayCollection.Name)]
public class LedgerTests(GatewayFixture fx)
{
    private static int Expected(params string[] texts) => texts.Sum(Tokens.Count);

    [Fact]
    public async Task A_completion_is_recorded_with_the_tokens_and_cost_the_provider_reported()
    {
        var s = await fx.CreateScenarioAsync();
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default", "Ledger check"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var usage = (await Chats.Json(r))["usage"]!;

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal(Outcomes.Completed, row.Outcome);
        Assert.Equal(200, row.HttpStatus);
        Assert.Equal((int)usage["prompt_tokens"]!, row.InputTokens);
        Assert.Equal((int)usage["completion_tokens"]!, row.OutputTokens);
        Assert.False(row.UsageEstimated);
        Assert.Equal(Chats.Header(r, "x-tollgate-cost-usd"), Pricing.Format(row.CostUsd));
        Assert.True(row.CostUsd > 0);
        Assert.Equal((s.TeamId, s.ApplicationId, s.KeyId), (row.TeamId!.Value, row.ApplicationId!.Value, row.VirtualKeyId!.Value));
        Assert.Equal(("chat-default", "simulated", "fake-fast"), (row.ModelAlias, row.Provider, row.Model));
        Assert.Equal(0, row.FallbackCount);
        Assert.NotNull(row.TtfbMs);
        Assert.NotNull(row.UpstreamMs);

        // the serving attempt is still open when the row is queued; its time at the provider counts all the same: a stream
        // of the simulated provider takes a chunk interval (15 ms here) per word
        var streamed = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default", "Ledger check", stream: true));
        await streamed.Content.ReadAsStringAsync();
        var streamedRow = await fx.LedgerRowAsync(streamed);
        Assert.True(streamedRow.UpstreamMs >= 100, $"upstream {streamedRow.UpstreamMs} ms of {streamedRow.LatencyMs} ms");
        Assert.True(streamedRow.UpstreamMs <= streamedRow.LatencyMs);

        // no prompt text, only its hash and length (FR-AC-06)
        Assert.Matches("^[0-9a-f]{64}$", row.PromptHash);
        Assert.Equal("Be brief.".Length + "Ledger check".Length, row.PromptChars);
        Assert.Null(row.Excerpt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stream_is_recorded_with_the_reported_usage_whether_or_not_the_client_asked_for_it(bool includeUsage)
    {
        var s = await fx.CreateScenarioAsync();
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default", "Stream ledger", stream: true, includeUsage: includeUsage));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal(includeUsage, text.Contains("\"usage\"", StringComparison.Ordinal));

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal(Outcomes.Completed, row.Outcome);
        Assert.Equal(Expected("Be brief.", "Stream ledger"), row.InputTokens);
        Assert.Equal(Expected(Models.FixedAnswer), row.OutputTokens);
        Assert.False(row.UsageEstimated);
        Assert.True(row.CostUsd > 0);
    }

    [Fact]
    public async Task A_stream_that_breaks_is_recorded_with_estimated_tokens()
    {
        var s = await fx.CreateScenarioAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, Chats.Path) { Content = JsonContent.Create(Chats.Body("test-drop", stream: true)) };
        var r = await fx.Proxy(s.Key).SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        try { await r.Content.ReadAsStringAsync(); } catch (Exception ex) when (ex is HttpRequestException or IOException) { }

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal(Outcomes.ProviderError, row.Outcome);
        Assert.True(row.UsageEstimated);
        Assert.Equal(Expected("Be brief.", "Hello there."), row.InputTokens);
        Assert.InRange(row.OutputTokens, 1, Expected(Models.FixedAnswer) - 1);
    }

    [Fact]
    public async Task Rejected_requests_are_recorded_at_zero_cost()
    {
        var s = await fx.CreateScenarioAsync();
        var badKey = await fx.Proxy("tg_live_" + new string('x', 43)).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"));
        var notAllowed = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-large"));
        var invalid = await fx.Proxy(s.Key).PostAsync(Chats.Path, new StringContent("[1,2]", Encoding.UTF8, "application/json"));

        var rows = new[] { await fx.LedgerRowAsync(badKey), await fx.LedgerRowAsync(notAllowed), await fx.LedgerRowAsync(invalid) };
        Assert.Equal(new[] { Outcomes.InvalidKey, Outcomes.ModelNotAllowed, Outcomes.InvalidRequest }, rows.Select(r => r.Outcome));
        Assert.Equal(new[] { 401, 403, 400 }, rows.Select(r => r.HttpStatus));
        Assert.All(rows, r => Assert.Equal((0m, 0, 0), (r.CostUsd, r.InputTokens, r.OutputTokens)));
        Assert.Null(rows[0].VirtualKeyId);
        Assert.Equal(s.KeyId, rows[1].VirtualKeyId);
        Assert.Equal("chat-large", rows[1].ModelAlias);
        Assert.Null(rows[1].Provider);
    }

    [Fact]
    public async Task The_key_is_marked_as_used()
    {
        var s = await fx.CreateScenarioAsync();
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"));
        await fx.LedgerRowAsync(r);
        await using var db = fx.OwnerDb();
        Assert.NotNull((await db.VirtualKeys.SingleAsync(k => k.Id == s.KeyId)).LastUsedAt);
    }
}

/// <summary>FR-LM-01 to FR-LM-03: limits per key, answered with 429 and Retry-After.</summary>
[Collection(GatewayCollection.Name)]
public class RateLimitTests(GatewayFixture fx)
{
    [Fact]
    public async Task Requests_over_the_per_minute_limit_get_429_and_another_key_is_unaffected()
    {
        await GatewayFixture.AwayFromMinuteBoundaryAsync();
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { RequestsPerMinute = 3 });
        var client = fx.Proxy(s.Key);
        for (var i = 2; i >= 0; i--)
        {
            var ok = await client.PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(i.ToString(), Chats.Header(ok, "x-ratelimit-remaining-requests"));
        }

        var refused = await client.PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        var retryAfter = int.Parse(refused.Headers.GetValues("Retry-After").Single());
        Assert.InRange(retryAfter, 1, 60);
        var error = (await Chats.Json(refused))["error"]!;
        Assert.Equal("rate_limit_exceeded", (string?)error["code"]);
        Assert.Equal("requests_per_minute", (string?)error["tollgate"]!["limit"]);
        Assert.Equal(Outcomes.RateLimited, (await fx.LedgerRowAsync(refused)).Outcome);

        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy().PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"))).StatusCode);
    }

    [Fact]
    public async Task Tokens_are_counted_as_an_estimate_and_corrected_with_the_reported_usage()
    {
        await GatewayFixture.AwayFromMinuteBoundaryAsync();
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { TokensPerMinute = 100 });
        var client = fx.Proxy(s.Key);
        // estimate: 1 input token + an output limit of 60 = 61. Reported: 1 + 26 = 27.
        var body = Chats.Body("chat-default", "hi", maxTokens: 60, system: false);
        var first = await client.PostAsJsonAsync(Chats.Path, body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("39", Chats.Header(first, "x-ratelimit-remaining-tokens"));

        // 27 + 61 = 88: admitted only because the estimate of the first was corrected to its usage
        var second = await client.PostAsJsonAsync(Chats.Path, body);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("12", Chats.Header(second, "x-ratelimit-remaining-tokens"));

        var third = await client.PostAsJsonAsync(Chats.Path, body); // 54 + 61 > 100
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal("tokens_per_minute", (string?)(await Chats.Json(third))["error"]!["tollgate"]!["limit"]);
    }

    [Fact]
    public async Task A_request_larger_than_the_token_limit_itself_is_refused_with_400()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { TokensPerMinute = 100 });
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-default", maxTokens: 200));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("request_too_large", (string?)(await Chats.Json(r))["error"]!["code"]);
    }

    [Fact]
    public async Task Requests_beyond_the_concurrency_limit_get_429()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { MaxConcurrent = 1 });
        var client = fx.Proxy(s.Key);
        var slow = client.PostAsJsonAsync(Chats.Path, Chats.Body("test-slow")); // held until the 1.5 s first-byte limit
        await Task.Delay(300);
        var refused = await client.PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("1", refused.Headers.GetValues("Retry-After").Single());
        Assert.Equal("concurrent_requests", (string?)(await Chats.Json(refused))["error"]!["tollgate"]!["limit"]);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await slow).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chats.Path, Chats.Body("chat-default"))).StatusCode);
    }
}

/// <summary>
/// The budget test suite of FR-LM-05 (done-when of Day 3: "A hard budget stops requests in the budget tests"). Every request
/// costs exactly 0.021 USD at the pricey provider, and reserves exactly that.
/// </summary>
[Collection(GatewayCollection.Name)]
public class BudgetTests(GatewayFixture fx)
{
    private static readonly Dictionary<string, string[]> PriceyRoute = new() { ["pricey-chat"] = ["pricey/fake-fast"] };

    [Fact]
    public async Task A_hard_budget_stops_requests_before_spend_exceeds_it()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, AppBudgetUsd = 0.10m });
        var client = fx.Proxy(s.Key);
        for (var i = 1; i <= 4; i++)
        {
            var ok = await client.PostAsJsonAsync(Chats.Path, Chats.Pricey());
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("0.021000", Chats.Header(ok, "x-tollgate-cost-usd"));
            // the remaining amount counts this request's reservation
            Assert.Equal(Pricing.Format(0.10m - i * Chats.PriceyCost), Chats.Header(ok, "x-tollgate-budget-remaining-usd"));
        }

        // 0.084 spent + 0.021 reserved > 0.10
        var refused = await client.PostAsJsonAsync(Chats.Path, Chats.Pricey());
        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.False(refused.Headers.Contains("Retry-After"));
        var error = (await Chats.Json(refused))["error"]!;
        Assert.Equal("budget_exceeded", (string?)error["code"]);
        Assert.Equal("insufficient_quota", (string?)error["type"]);
        Assert.Contains($"application {s.ApplicationName}", (string?)error["message"]);
        var details = error["tollgate"]!;
        Assert.Equal(("application", "0.10", "0.084000"), ((string?)details["scope"], (string?)details["limitUsd"], (string?)details["spentUsd"]));
        var nextMonth = BillingPeriod.NextStart(DateTimeOffset.UtcNow);
        Assert.Equal(nextMonth.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), (string?)details["resetsAt"]);

        var rows = await fx.LedgerRowsAsync(s.ApplicationId, 5);
        Assert.Equal(0.084m, rows.Sum(r => r.CostUsd));
        Assert.True(rows.Sum(r => r.CostUsd) <= 0.10m);
        Assert.Equal((Outcomes.BudgetExceeded, 402, 0m), (rows[^1].Outcome, rows[^1].HttpStatus, rows[^1].CostUsd));
        Assert.Null(rows[^1].Provider); // the refused request never reached a provider
    }

    [Fact]
    public async Task Concurrent_requests_cannot_overspend_a_hard_budget()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, AppBudgetUsd = 0.10m });
        var client = fx.Proxy(s.Key);
        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.PostAsJsonAsync(Chats.Path, Chats.Pricey())));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(16, responses.Count(r => r.StatusCode == HttpStatusCode.PaymentRequired));
        var rows = await fx.LedgerRowsAsync(s.ApplicationId, 20);
        Assert.Equal(0.084m, rows.Sum(r => r.CostUsd));
    }

    [Fact]
    public async Task A_team_budget_covers_every_application_of_the_team()
    {
        var a = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, TeamBudgetUsd = 0.05m });
        var b = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, TeamId = a.TeamId });
        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(a.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(a.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);

        var refused = await fx.Proxy(b.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey()); // 0.042 + 0.021 > 0.05
        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal("team", (string?)(await Chats.Json(refused))["error"]!["tollgate"]!["scope"]);
    }

    [Fact]
    public async Task A_soft_budget_admits_past_its_limit_and_records_warnings_at_80_and_100_percent()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, AppBudgetUsd = 0.05m, Mode = BudgetMode.Soft });
        for (var i = 0; i < 4; i++) // 0.084 against 0.05: all admitted
            Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);

        List<AuditEvent> warnings = [];
        for (var i = 0; i < 100 && warnings.Count < 2; i++)
        {
            await using var db = fx.OwnerDb();
            warnings = await db.AuditEvents.Where(e => e.Action == AuditActions.BudgetWarning && e.TargetId == s.AppBudgetId).ToListAsync();
            await Task.Delay(50);
        }
        Assert.Equal(2, warnings.Count);
        var thresholds = warnings.Select(w => (int)JsonNode.Parse(w.After!)!["thresholdPct"]!).Order();
        Assert.Equal(new[] { 80, 100 }, thresholds);
        Assert.All(warnings, w => Assert.Equal("system", w.ActorLabel));
    }

    [Fact]
    public async Task Raising_the_limit_through_the_admin_API_admits_requests_again()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, AppBudgetUsd = 0.03m });
        var client = fx.Proxy(s.Key);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);
        Assert.Equal(HttpStatusCode.PaymentRequired, (await client.PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);

        var security = await fx.As(UserRole.Security);
        Assert.Equal(HttpStatusCode.Forbidden, (await security.PutAsJsonAsync($"/admin/v1/budgets/{s.AppBudgetId}", new { limitUsd = 1.00m })).StatusCode);

        var finance = await fx.As(UserRole.Finance);
        var read = await Chats.Json(await finance.GetAsync($"/admin/v1/budgets/{s.AppBudgetId}"));
        Assert.Equal(("0.03", "0.021000", "hard"), ((string?)read["limitUsd"], (string?)read["spentUsd"], (string?)read["mode"]));
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync($"/admin/v1/budgets/{s.AppBudgetId}", new { limitUsd = 1.001m })).StatusCode);
        // nothing to change (a limit that was not a number arrives as null): refused, not audited as an update
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync($"/admin/v1/budgets/{s.AppBudgetId}", new { limitUsd = (decimal?)null })).StatusCode);
        var put = await finance.PutAsJsonAsync($"/admin/v1/budgets/{s.AppBudgetId}", new { limitUsd = 1.00m });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal("1.00", (string?)(await Chats.Json(put))["limitUsd"]);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);
        await using var db = fx.OwnerDb();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.BudgetUpdated && e.TargetId == s.AppBudgetId));
    }

    [Fact]
    public async Task Budgets_can_be_created_once_per_scope()
    {
        var s = await fx.CreateScenarioAsync();
        var finance = await fx.As(UserRole.Finance);
        var created = await finance.PostAsJsonAsync("/admin/v1/budgets", new { teamId = s.TeamId, limitUsd = 50m, mode = "soft", warnAtPct = 70 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await Chats.Json(created);
        Assert.Equal(("team", "50.00", "soft", 70), ((string?)body["scope"], (string?)body["limitUsd"], (string?)body["mode"], (int)body["warnAtPct"]!));
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsJsonAsync("/admin/v1/budgets", new { teamId = s.TeamId, limitUsd = 5m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostAsJsonAsync("/admin/v1/budgets", new { teamId = s.TeamId, applicationId = s.ApplicationId, limitUsd = 5m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostAsJsonAsync("/admin/v1/budgets", new { applicationId = s.ApplicationId, limitUsd = -1m })).StatusCode);

        var list = await Chats.Json(await finance.GetAsync("/admin/v1/budgets?pageSize=100"));
        Assert.True((int)list["total"]! >= 1);
    }

    [Fact]
    public async Task Spend_is_rebuilt_from_the_ledger_when_the_gateway_restarts()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = PriceyRoute, AppBudgetUsd = 0.05m });
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);
        await fx.LedgerRowsAsync(s.ApplicationId, 2);

        // a second gateway process: its totals come from the ledger only
        await using var restarted = fx.Factory.WithWebHostBuilder(_ => { });
        var client = restarted.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", s.Key);
        var refused = await client.PostAsJsonAsync(Chats.Path, Chats.Pricey()); // 0.042 + 0.021 > 0.05
        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal("0.042000", (string?)(await Chats.Json(refused))["error"]!["tollgate"]!["spentUsd"]);
    }
}

/// <summary>FR-AC-04: spend and tokens by team, application, model and day.</summary>
[Collection(GatewayCollection.Name)]
public class UsageSummaryTests(GatewayFixture fx)
{
    [Fact]
    public async Task The_summary_groups_the_ledger_by_team_application_model_and_day()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = new() { ["pricey-chat"] = ["pricey/fake-fast"] }, AppBudgetUsd = 1m });
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Pricey())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("chat-large"))).StatusCode);
        await fx.LedgerRowsAsync(s.ApplicationId, 4);

        var security = await fx.As(UserRole.Security); // every role may read usage
        var byApp = await Chats.Json(await security.GetAsync("/admin/v1/usage/summary?groupBy=application"));
        Assert.Equal("USD", (string?)byApp["currency"]);
        var item = byApp["items"]!.AsArray().Single(i => (string?)i!["applicationId"] == s.ApplicationId.ToString())!;
        Assert.Equal((4, 3, 1), ((int)item["requests"]!, (int)item["completed"]!, (int)item["rejected"]!));
        Assert.Equal((3, 60), ((int)item["inputTokens"]!, (int)item["outputTokens"]!));
        Assert.Equal(("0.063000", "1.00", s.ApplicationName), ((string?)item["costUsd"], (string?)item["budgetUsd"], (string?)item["application"]));

        var byTeam = await Chats.Json(await security.GetAsync("/admin/v1/usage/summary?groupBy=team"));
        Assert.Equal("0.063000", (string?)byTeam["items"]!.AsArray().Single(i => (string?)i!["teamId"] == s.TeamId.ToString())!["costUsd"]);

        var byModel = await Chats.Json(await security.GetAsync("/admin/v1/usage/summary?groupBy=model"));
        Assert.Contains(byModel["items"]!.AsArray(), i => (string?)i!["model"] == "pricey/fake-fast");

        var today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        var byDay = await Chats.Json(await security.GetAsync($"/admin/v1/usage/summary?groupBy=day&from={today}&to={today}"));
        var day = byDay["items"]!.AsArray().Single()!;
        Assert.Equal(today, (string?)day["day"]);
        Assert.Equal((string?)byDay["totals"]!["costUsd"], (string?)day["costUsd"]);

        Assert.Equal(HttpStatusCode.BadRequest, (await security.GetAsync("/admin/v1/usage/summary?groupBy=prompt")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await security.GetAsync("/admin/v1/usage/summary?from=2026-12-05&to=2026-12-01")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().GetAsync("/admin/v1/usage/summary")).StatusCode);
    }
}
