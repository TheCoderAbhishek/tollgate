using System.Net;
using System.Net.Http.Json;
using Tollgate.Core.Model;
using Tollgate.FakeProvider;

namespace Tollgate.IntegrationTests;

/// <summary>
/// Fault injection for routing (FR-RT-02, FR-RT-03, UC-07): the next target answers when one fails before the first byte,
/// and a target that keeps failing is skipped. Each test uses targets of its own provider, so circuits are not shared.
/// </summary>
[Collection(GatewayCollection.Name)]
public class FallbackTests(GatewayFixture fx)
{
    private int CallsTo(string host) => fx.Outgoing.Count(o => o.Uri!.Host == host);

    [Theory]
    [InlineData(Models.Error500)]
    [InlineData(Models.Error429)]
    public async Task A_target_that_fails_is_replaced_by_the_next_one(string failing)
    {
        var alias = $"fallback-{failing}";
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = new() { [alias] = [$"simulated-b/{failing}", "simulated/fake-fast"] } });
        var before = CallsTo("simulated-b");

        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body(alias));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("simulated/fake-fast", Chats.Header(r, "x-tollgate-served-by"));
        Assert.Equal(Models.FixedAnswer, (string?)(await Chats.Json(r))["choices"]![0]!["message"]!["content"]);
        Assert.Equal(before + 1, CallsTo("simulated-b"));

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal((Outcomes.Completed, 1, "simulated", "fake-fast"), (row.Outcome, row.FallbackCount, row.Provider, row.Model));
    }

    [Fact]
    public async Task A_stream_whose_first_target_times_out_is_served_by_the_next_target()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = new() { ["fallback-stream"] = ["simulated-b/fake-slow", "simulated/fake-fast"] } });
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("fallback-stream", stream: true));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("simulated/fake-fast", Chats.Header(r, "x-tollgate-served-by"));
        var text = await r.Content.ReadAsStringAsync();
        Assert.EndsWith("data: [DONE]\n\n", text);

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal((Outcomes.Completed, 1), (row.Outcome, row.FallbackCount));
        Assert.True(row.UpstreamMs >= 1500); // the first-byte limit of the first target is part of the time at providers
    }

    [Fact]
    public async Task When_every_target_fails_the_answer_is_503_and_the_ledger_counts_the_attempts()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions { Routes = new() { ["all-fail"] = ["simulated-b/fake-500", "simulated-b/fake-429"] } });
        var r = await fx.Proxy(s.Key).PostAsJsonAsync(Chats.Path, Chats.Body("all-fail"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var error = (await Chats.Json(r))["error"]!;
        Assert.Equal("provider_unavailable", (string?)error["code"]);
        Assert.Equal("rate_limited", (string?)error["tollgate"]!["reason"]); // the last target's failure

        var row = await fx.LedgerRowAsync(r);
        Assert.Equal((Outcomes.ProviderUnavailable, 503, 1, 0m), (row.Outcome, row.HttpStatus, row.FallbackCount, row.CostUsd));
    }

    [Fact]
    public async Task The_circuit_opens_after_repeated_failures_and_the_target_is_skipped()
    {
        var s = await fx.CreateScenarioAsync(new ScenarioOptions
        {
            Routes = new() { ["breaker-chat"] = ["simulated-c/fake-500", "simulated/fake-fast"], ["breaker-only"] = ["simulated-c/fake-500"] },
        });
        var client = fx.Proxy(s.Key);
        var before = CallsTo("simulated-c");

        // 10 calls within 30 s, all failed: the circuit of simulated-c/fake-500 opens
        for (var i = 0; i < 10; i++)
        {
            var r = await client.PostAsJsonAsync(Chats.Path, Chats.Body("breaker-chat"));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Equal(before + 10, CallsTo("simulated-c"));

        var skipped = await client.PostAsJsonAsync(Chats.Path, Chats.Body("breaker-chat"));
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Equal(before + 10, CallsTo("simulated-c")); // not called again
        Assert.Equal(0, (await fx.LedgerRowAsync(skipped)).FallbackCount);

        var open = await client.PostAsJsonAsync(Chats.Path, Chats.Body("breaker-only"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, open.StatusCode);
        Assert.Equal("circuit_open", (string?)(await Chats.Json(open))["error"]!["tollgate"]!["reason"]);
        Assert.Equal(before + 10, CallsTo("simulated-c"));
    }
}
