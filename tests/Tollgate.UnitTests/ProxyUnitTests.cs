using System.Text.Json.Nodes;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Routing;

namespace Tollgate.UnitTests;

public class StreamRewriterTests
{
    private static List<string> Event(string data) => [$"data: {data}"];

    [Fact]
    public void Content_chunks_pass_byte_for_byte()
    {
        const string data = "{\"id\":\"x\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Gr\\u00fc\\u00dfe\"}}]}";
        var r = StreamRewriter.Rewrite(Event(data), clientWantsUsage: false);
        Assert.Equal($"data: {data}\n\n", r.Text);
        Assert.False(r.IsDone);
        Assert.Null(r.Usage);
    }

    [Fact]
    public void A_usage_only_chunk_is_read_and_dropped_when_the_client_did_not_ask()
    {
        var r = StreamRewriter.Rewrite(Event("{\"choices\":[],\"usage\":{\"prompt_tokens\":58,\"completion_tokens\":124,\"total_tokens\":182}}"), false);
        Assert.Null(r.Text);
        Assert.Equal(new TokenUsage(58, 124), r.Usage);
    }

    [Fact]
    public void A_usage_only_chunk_is_kept_when_the_client_asked()
    {
        var data = "{\"choices\":[],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":7,\"total_tokens\":12}}";
        var r = StreamRewriter.Rewrite(Event(data), true);
        Assert.Equal($"data: {data}\n\n", r.Text);
        Assert.Equal(new TokenUsage(5, 7), r.Usage);
    }

    [Fact]
    public void Usage_on_a_content_chunk_is_removed_and_the_content_kept()
    {
        var r = StreamRewriter.Rewrite(Event("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"é\"}}],\"usage\":null}"), false);
        var chunk = JsonNode.Parse(r.Text!["data: ".Length..])!.AsObject();
        Assert.False(chunk.ContainsKey("usage"));
        Assert.Equal("é", (string?)chunk["choices"]![0]!["delta"]!["content"]);
        Assert.Contains("é", r.Text); // not escaped as é
        Assert.Null(r.Usage);
    }

    [Fact]
    public void Done_comments_and_other_fields_pass_unchanged()
    {
        Assert.True(StreamRewriter.Rewrite(Event("[DONE]"), false).IsDone);
        Assert.Equal(": keep-alive\n\n", StreamRewriter.Rewrite([": keep-alive"], false).Text);
        Assert.Equal("event: ping\ndata: {}\n\n", StreamRewriter.Rewrite(["event: ping", "data: {}"], false).Text);
        Assert.Equal("data: not json\n\n", StreamRewriter.Rewrite(Event("not json"), false).Text);
    }

    [Fact]
    public async Task The_reader_splits_events_on_blank_lines()
    {
        var text = "data: {\"a\":1}\n\n: comment\n\ndata: [DONE]\n\n";
        var reader = new SseReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        Assert.Equal(["data: {\"a\":1}"], await reader.ReadEventAsync(default));
        Assert.Equal([": comment"], await reader.ReadEventAsync(default));
        Assert.Equal(["data: [DONE]"], await reader.ReadEventAsync(default));
        Assert.Null(await reader.ReadEventAsync(default));
    }
}

public class PricingTests
{
    [Fact]
    public void The_cost_of_the_prd_example_is_0_000083()
    {
        var price = new ModelPriceView("p", "m", 0.15m, 0.60m, DateTimeOffset.MinValue);
        var cost = Pricing.Cost(new TokenUsage(58, 124), price);
        Assert.Equal(0.000083m, cost);
        Assert.Equal("0.000083", Pricing.Format(cost));
    }

    [Fact]
    public void The_price_in_force_is_the_latest_that_took_effect()
    {
        var jan = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var snapshot = new GatewaySnapshot([], [], [], [
            new ModelPriceView("p", "m", 1m, 1m, jan),
            new ModelPriceView("p", "m", 2m, 2m, jan.AddMonths(6)),
        ], jan);
        Assert.Null(snapshot.PriceAt("p", "m", jan.AddDays(-1)));
        Assert.Equal(1m, snapshot.PriceAt("p", "m", jan.AddMonths(3))!.InputPerMTok);
        Assert.Equal(2m, snapshot.PriceAt("p", "m", jan.AddMonths(6))!.InputPerMTok);
        Assert.Null(snapshot.PriceAt("p", "other", jan.AddMonths(6)));
    }

    [Fact]
    public void Targets_are_ordered_by_position()
    {
        var snapshot = new GatewaySnapshot([], [], [
            KeyValuePair.Create("chat", new RouteTarget("b", "second", 1)),
            KeyValuePair.Create("chat", new RouteTarget("a", "first", 0)),
        ], [], DateTimeOffset.UtcNow);
        Assert.Equal(["a/first", "b/second"], snapshot.Targets("chat").Select(t => t.Label));
        Assert.Empty(snapshot.Targets("none"));
    }
}

public class KeyParsingTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Bearer", null)]
    [InlineData("Bearer   ", null)]
    [InlineData("Basic abc", null)]
    [InlineData("Bearer tg_abc", "tg_abc")]
    [InlineData("bearer  tg_abc ", "tg_abc")]
    public void The_bearer_token_is_read_from_the_authorization_header(string? header, string? token) =>
        Assert.Equal(token, KeyAuthenticator.BearerToken(header));

    [Fact]
    public void Expiry_is_inclusive()
    {
        var now = DateTimeOffset.UtcNow;
        var grant = new KeyGrant(Guid.NewGuid(), "tg_x", Guid.NewGuid(), "app", Guid.NewGuid(), Guid.NewGuid(), now);
        Assert.True(grant.IsExpiredAt(now));
        Assert.False(grant.IsExpiredAt(now.AddSeconds(-1)));
        Assert.False((grant with { ExpiresAt = null }).IsExpiredAt(now));
    }

    [Fact]
    public void Providers_resolve_from_configuration_only_and_need_an_http_address()
    {
        var options = new ProvidersOptions();
        options.Endpoints["good"] = new ProviderEndpoint { BaseUrl = "https://api.example.com/v1/", ApiKey = "k" };
        options.Endpoints["ftp"] = new ProviderEndpoint { BaseUrl = "ftp://example.com" };
        options.Endpoints["relative"] = new ProviderEndpoint { BaseUrl = "/v1" };
        var registry = new ProviderRegistry(Microsoft.Extensions.Options.Options.Create(options));
        Assert.Equal("https://api.example.com/v1/chat/completions", registry.Resolve("good")!.Value.ChatCompletions.ToString());
        Assert.Equal("k", registry.Resolve("GOOD")!.Value.ApiKey);
        Assert.Null(registry.Resolve("ftp"));
        Assert.Null(registry.Resolve("relative"));
        Assert.Null(registry.Resolve("unknown"));
    }
}
