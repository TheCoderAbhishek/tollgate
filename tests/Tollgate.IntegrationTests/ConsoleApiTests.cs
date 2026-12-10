using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Tollgate.Core.Model;
using Tollgate.FakeProvider;

namespace Tollgate.IntegrationTests;

/// <summary>
/// The read models of the console (Day 5): the request log and request view (S-04, S-05), the audit log (S-08), the
/// overview (S-02) and keys and budgets (S-03), with the role rules of PRD section 15; and the console served by the gateway.
/// </summary>
[Collection(GatewayCollection.Name)]
public class ConsoleApiTests(GatewayFixture fx)
{
    private static async Task<JsonNode> Json(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task The_request_view_shows_the_targets_tried_the_stage_times_and_the_cost()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { AppBudgetUsd = 50m, Routes = new() { ["console-fallback"] = ["simulated-b/" + Models.Error500, "simulated/fake-fast"] } });
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("console-fallback"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var row = await fx.LedgerRowAsync(r);
        var id = r.Headers.GetValues("x-tollgate-request-id").Single();

        // every role can read the request log (PRD section 14)
        var view = await Json(await (await fx.As(UserRole.Finance)).GetAsync($"/admin/v1/requests/{id}"));
        Assert.Equal(id, (string?)view["id"]);
        Assert.Equal(s.ApplicationName, (string?)view["application"]!["name"]);
        Assert.Equal(("completed", 200, 1), ((string?)view["outcome"], (int)view["httpStatus"]!, (int)view["fallbackCount"]!));
        Assert.Equal(row.CostUsd.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture), (string?)view["costUsd"]);
        Assert.Equal("0.15", (string?)view["price"]!["inputPerMTok"]);
        Assert.Equal("50.00", (string?)view["budget"]!["limitUsd"]);

        var attempts = view["attempts"]!.AsArray();
        Assert.Equal(2, attempts.Count);
        Assert.Equal(("simulated-b", "failed", "server_error", 500), ((string?)attempts[0]!["provider"], (string?)attempts[0]!["result"], (string?)attempts[0]!["reason"], (int?)attempts[0]!["providerStatus"]));
        Assert.Equal(("simulated", "served"), ((string?)attempts[1]!["provider"], (string?)attempts[1]!["result"]));
        Assert.True((int)attempts[1]!["startMs"]! >= (int)attempts[0]!["startMs"]!);

        var t = view["timings"]!;
        Assert.NotNull((int?)t["admitMs"]);
        Assert.NotNull((int?)t["guardMs"]);
        Assert.Equal(row.LatencyMs - row.UpstreamMs, (int?)t["addedMs"]);
        Assert.Equal(row.PromptHash?.Trim(), (string?)view["promptHash"]);
        Assert.Null((string?)view["excerpt"]); // the scenario policy stores no excerpt

        // the log lists it, filtered by application, newest first
        var list = await Json(await (await fx.As(UserRole.Security)).GetAsync($"/admin/v1/requests?applicationId={s.ApplicationId}"));
        Assert.Equal(1, (int)list["total"]!);
        Assert.Equal(id, (string?)list["items"]![0]!["id"]);
        Assert.Equal("simulated/fake-fast", $"{list["items"]![0]!["provider"]}/{list["items"]![0]!["model"]}");
    }

    [Fact]
    public async Task The_request_view_lists_guardrail_events_by_type_and_count_never_values()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = new() { ["console-echo"] = ["simulated/fake-echo"] } });
        var email = $"console.{Guid.NewGuid():N}@example.com";
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("console-echo", $"Write to {email} today."));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await fx.LedgerRowAsync(r);
        var id = r.Headers.GetValues("x-tollgate-request-id").Single();

        var admin = await fx.As(UserRole.Administrator);
        var raw = await (await admin.GetAsync($"/admin/v1/requests/{id}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(email, raw, StringComparison.OrdinalIgnoreCase);
        var view = JsonNode.Parse(raw)!;
        var pii = view["guardrailEvents"]!.AsArray().Single(e => (string?)e!["guardrail"] == "pii");
        Assert.Equal(("replaced", 1), ((string?)pii!["action"], (int)pii["details"]!["entities"]!["EMAIL"]!));
        Assert.Equal("enforce", (string?)view["policy"]!["pii"]);

        var list = await Json(await admin.GetAsync($"/admin/v1/requests?requestId={id}"));
        Assert.Contains("pii:replaced", list["items"]![0]!["guardrails"]!.AsArray().Select(g => (string?)g));
    }

    [Fact]
    public async Task The_request_log_rejects_bad_filters_and_unknown_ids()
    {
        var admin = await fx.As(UserRole.Administrator);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/admin/v1/requests?outcome=finished")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/admin/v1/requests?requestId=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/admin/v1/requests/req_{Guid.NewGuid():N}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/admin/v1/requests/not-an-id")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().GetAsync("/admin/v1/requests")).StatusCode);
    }

    [Fact]
    public async Task The_audit_log_is_for_administrators_and_security_and_filters_by_action_prefix()
    {
        var admin = await fx.As(UserRole.Administrator);
        var s = await fx.CreateScenarioAsync();
        var created = await admin.PostAsJsonAsync($"/admin/v1/applications/{s.ApplicationId}/keys", new { name = "audit-check" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var issued = await Json(created);
        var keyId = (string?)issued["id"];
        var secret = (string)issued["secret"]!;

        var page = await Json(await (await fx.As(UserRole.Security)).GetAsync($"/admin/v1/audit?action=key.&targetId={keyId}"));
        var e = page["items"]!.AsArray().Single()!;
        Assert.Equal("key.created", (string?)e["action"]);
        Assert.Equal("Administrator", (string?)e["actorRole"]);
        Assert.DoesNotContain(secret, page.ToJsonString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Forbidden, (await (await fx.As(UserRole.Finance)).GetAsync("/admin/v1/audit")).StatusCode);
    }

    [Fact]
    public async Task The_overview_and_key_summary_show_budget_use_and_status()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { AppBudgetUsd = 1m, TeamBudgetUsd = 10m });
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("test-fast"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await fx.LedgerRowAsync(r);

        var overview = await Json(await (await fx.As(UserRole.Security)).GetAsync($"/admin/v1/overview?teamId={s.TeamId}"));
        Assert.Equal(1, (int)overview["requests"]!);
        Assert.Equal("10.00", (string?)overview["budgetUsd"]);
        var app = overview["applications"]!.AsArray().Single()!;
        Assert.Equal((s.ApplicationName, "active"), ((string?)app["name"], (string?)app["status"]));
        Assert.Null((string?)app["keyPrefix"]); // the overview carries no key prefix: security may not see keys

        var finance = await fx.As(UserRole.Finance);
        var summary = await Json(await finance.GetAsync($"/admin/v1/applications/summary?teamId={s.TeamId}"));
        var row = summary["items"]!.AsArray().Single()!;
        Assert.StartsWith("tg_", (string?)row["keyPrefix"]);
        Assert.Equal(1, (int)summary["counts"]!["active"]!);
        Assert.True(decimal.Parse((string)row["budget"]!["spentUsd"]!, System.Globalization.CultureInfo.InvariantCulture) > 0); // usedPct rounds a tiny call to 0.0
        Assert.Equal(HttpStatusCode.Forbidden, (await (await fx.As(UserRole.Security)).GetAsync("/admin/v1/applications/summary")).StatusCode);

        // a newer key of the demo traffic generator does not take the place of the application's own key
        var ownPrefix = (string?)row["keyPrefix"];
        var admin = await fx.As(UserRole.Administrator);
        await Json(await admin.PostAsJsonAsync($"/admin/v1/applications/{s.ApplicationId}/keys", new { name = Tollgate.Gateway.Hosting.DemoTrafficGenerator.KeyName }));
        var after = (await Json(await finance.GetAsync($"/admin/v1/applications/summary?teamId={s.TeamId}")))["items"]!.AsArray().Single()!;
        Assert.Equal((ownPrefix, 2), ((string?)after["keyPrefix"], (int)after["activeKeys"]!));
    }

    [Fact]
    public async Task The_gateway_serves_the_console_with_a_strict_policy_and_keeps_api_404s()
    {
        var client = fx.Anonymous();
        var page = await client.GetAsync("/requests/req_0193");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Tollgate console", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("no-cache", page.Headers.CacheControl?.ToString());

        var asset = await client.GetAsync("/assets/index-test.js");
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Contains("immutable", asset.Headers.CacheControl?.ToString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/v1/no-such-thing")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/v1/no-such-thing")).StatusCode);
        Assert.True((bool)(await Json(await client.GetAsync("/admin/v1/auth/demo")))["enabled"]!);
    }
}
