using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Tollgate.Core.Gateway;
using Tollgate.Core.Model;
using Tollgate.FakeProvider;

namespace Tollgate.IntegrationTests;

/// <summary>The proxy API against the simulated provider: FR-PX-01..07, FR-KY-01/03/05, FR-RT-04..06 and the error contract.</summary>
[Collection(GatewayCollection.Name)]
public class ProxyTests(GatewayFixture fx)
{
    private const string Path = "/v1/chat/completions";

    private static Dictionary<string, object?> Chat(string model, string user = "Hello there.", bool stream = false, bool includeUsage = false) => new()
    {
        ["model"] = model,
        ["messages"] = new object[] { new { role = "system", content = "Be brief." }, new { role = "user", content = user } },
        ["stream"] = stream,
        ["stream_options"] = includeUsage ? new { include_usage = true } : null,
    };

    private static async Task<JsonNode> Json(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    private static string Marker() => $"marker-{Guid.NewGuid():N}";

    private static async Task AssertError(HttpResponseMessage r, HttpStatusCode status, string? code)
    {
        Assert.Equal(status, r.StatusCode);
        var requestId = r.Headers.GetValues("x-tollgate-request-id").Single();
        Assert.Matches("^req_[0-9a-f]{32}$", requestId);
        var error = (await Json(r))["error"]!;
        Assert.Equal(code, (string?)error["code"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)error["message"]));
        Assert.NotNull((string?)error["type"]);
        Assert.Equal(requestId, (string?)error["tollgate"]!["requestId"]);
    }

    [Fact]
    public async Task A_completion_passes_through_with_the_request_id_served_by_and_cost_headers()
    {
        var r = await fx.Proxy().PostAsJsonAsync(Path, Chat("chat-default"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await Json(r);
        Assert.Equal(Models.FixedAnswer, (string?)body["choices"]![0]!["message"]!["content"]);
        Assert.Equal("fake-fast", (string?)body["model"]);
        Assert.Matches("^req_[0-9a-f]{32}$", r.Headers.GetValues("x-tollgate-request-id").Single());
        Assert.Equal("simulated/fake-fast", r.Headers.GetValues("x-tollgate-served-by").Single());

        // prices of the seed: US$0.15 and US$0.60 per million tokens
        var usage = new TokenUsage((int)body["usage"]!["prompt_tokens"]!, (int)body["usage"]!["completion_tokens"]!);
        var expected = Pricing.Cost(usage, new ModelPriceView("simulated", "fake-fast", 0.15m, 0.60m, DateTimeOffset.MinValue));
        Assert.Equal(Pricing.Format(expected), r.Headers.GetValues("x-tollgate-cost-usd").Single());
    }

    [Fact]
    public async Task A_key_the_cache_has_not_seen_is_found_in_the_database()
    {
        // written by another process (the nightly reset, another instance), so the gateway's cache has not been refreshed
        var issued = Tollgate.Core.Keys.VirtualKeySecret.Issue();
        await using (var db = fx.OwnerDb())
        {
            db.VirtualKeys.Add(new VirtualKey { ApplicationId = fx.ProxyApplicationId, Name = "out-of-band", KeyHash = issued.Hash, KeyPrefix = issued.Prefix, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var r = await fx.Proxy(issued.Secret).PostAsJsonAsync(Path, Chat("chat-default"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task The_provider_gets_its_own_key_the_target_model_and_every_other_field_unchanged()
    {
        var marker = Marker();
        var body = Chat("chat-default", user: marker);
        body["tools"] = new object[] { new { type = "function", function = new { name = "lookup", parameters = new { type = "object" } } } };
        body["metadata"] = new { ticket = "T-1", nested = new[] { 1, 2, 3 } };
        body["temperature"] = 0.2;
        var client = fx.Proxy();
        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", "session=client-cookie");
        request.Headers.Add("x-client-header", "should-not-pass");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);

        var sent = fx.Sent(marker);
        Assert.Equal("/v1/chat/completions", sent.Uri!.AbsolutePath);
        Assert.Equal($"Bearer {fx.ProviderKey}", sent.Headers["Authorization"]);
        Assert.DoesNotContain(fx.ProxyKey, string.Join("\n", sent.Headers.Values) + sent.Body);
        Assert.False(sent.Headers.ContainsKey("Cookie"));
        Assert.False(sent.Headers.ContainsKey("x-client-header"));

        var original = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(body))!.AsObject();
        var forwarded = JsonNode.Parse(sent.Body)!.AsObject();
        Assert.Equal("fake-fast", (string?)forwarded["model"]);
        foreach (var field in new[] { "messages", "tools", "metadata", "temperature", "stream" })
            Assert.True(JsonNode.DeepEquals(original[field], forwarded[field]), field);
        Assert.False(forwarded.ContainsKey("stream_options") && forwarded["stream_options"] is not null, "a non-streaming request is not given stream options");
    }

    [Fact]
    public async Task A_stream_arrives_event_by_event_and_the_usage_the_client_did_not_ask_for_is_removed()
    {
        var marker = Marker();
        var (response, chunks, done) = await StreamAsync(Chat("chat-default", user: marker, stream: true));
        Assert.True(done);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("simulated/fake-fast", response.Headers.GetValues("x-tollgate-served-by").Single());
        Assert.Equal(Models.FixedAnswer, Text(chunks));
        Assert.DoesNotContain(chunks, c => c.ContainsKey("usage"));
        Assert.Equal("stop", (string?)chunks[^1]["choices"]![0]!["finish_reason"]);

        // the gateway asked the provider for usage anyway, to account for the stream (FR-PX-07)
        Assert.Equal(true, (bool?)JsonNode.Parse(fx.Sent(marker).Body)!["stream_options"]!["include_usage"]);
    }

    [Fact]
    public async Task A_stream_keeps_the_usage_chunk_when_the_client_asked_for_it()
    {
        var (_, chunks, done) = await StreamAsync(Chat("chat-default", stream: true, includeUsage: true));
        Assert.True(done);
        var usage = chunks[^1];
        Assert.Empty(usage["choices"]!.AsArray());
        Assert.Equal(Tokens.Count("Be brief.") + Tokens.Count("Hello there."), (int)usage["usage"]!["prompt_tokens"]!);
        Assert.Equal(Models.FixedAnswer, Text(chunks));
    }

    [Fact]
    public async Task The_echo_model_shows_what_left_the_gateway()
    {
        var marker = Marker();
        var r = await fx.Proxy().PostAsJsonAsync(Path, Chat("test-echo", user: $"Please repeat {marker}."));
        Assert.Equal($"Please repeat {marker}.", (string?)(await Json(r))["choices"]![0]!["message"]!["content"]);
    }

    public static TheoryData<string?> BadKeys => new()
    {
        null,
        "Bearer",
        "Bearer sk-proj-not-a-tollgate-key",
        "Basic dXNlcjpwYXNz",
        "Bearer tg_" + new string('A', 43),
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public async Task Missing_malformed_and_unknown_keys_get_the_same_401(string? authorization)
    {
        var client = fx.Anonymous();
        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(Chat("chat-default")) };
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        var r = await client.SendAsync(request);
        await AssertError(r, HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);
    }

    [Fact]
    public async Task An_expired_key_and_a_console_token_are_refused()
    {
        await AssertError(await fx.Proxy(fx.ExpiredKey).PostAsJsonAsync(Path, Chat("chat-default")), HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);

        var admin = await fx.As(UserRole.Administrator);
        await AssertError(await admin.PostAsJsonAsync(Path, Chat("chat-default")), HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);
        // and a virtual key opens nothing in the admin API
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Proxy().GetAsync("/admin/v1/teams")).StatusCode);
    }

    [Fact]
    public async Task New_rotated_and_revoked_keys_take_effect_on_the_next_request()
    {
        var admin = await fx.As(UserRole.Administrator);
        var created = await Json(await admin.PostAsJsonAsync($"/admin/v1/applications/{fx.ProxyApplicationId}/keys", new { name = Marker() }));
        var keyId = (Guid)created["id"]!;
        var first = (string)created["secret"]!;
        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(first).PostAsJsonAsync(Path, Chat("chat-default"))).StatusCode);

        var second = (string)(await Json(await admin.PostAsync($"/admin/v1/keys/{keyId}/rotate", null)))["secret"]!;
        await AssertError(await fx.Proxy(first).PostAsJsonAsync(Path, Chat("chat-default")), HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);
        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy(second).PostAsJsonAsync(Path, Chat("chat-default"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/admin/v1/keys/{keyId}")).StatusCode);
        await AssertError(await fx.Proxy(second).PostAsJsonAsync(Path, Chat("chat-default")), HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);
    }

    [Fact]
    public async Task A_key_may_use_only_the_aliases_of_its_policy()
    {
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, Chat("chat-reasoning")), HttpStatusCode.Forbidden, ErrorCodes.ModelNotAllowed);
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, Chat("fake-fast")), HttpStatusCode.Forbidden, ErrorCodes.ModelNotAllowed);

        var models = await Json(await fx.Proxy().GetAsync("/v1/models"));
        Assert.Equal("list", (string?)models["object"]);
        var ids = models["data"]!.AsArray().Select(m => (string)m!["id"]!).ToList();
        Assert.Equal(["chat-default", "test-429", "test-500", "test-drop", "test-echo", "test-fast", "test-slow"], ids);
        await AssertError(await fx.Anonymous().GetAsync("/v1/models"), HttpStatusCode.Unauthorized, ErrorCodes.InvalidApiKey);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("max_completion_tokens")]
    public async Task An_output_limit_above_the_policy_cap_is_refused(string field)
    {
        var body = Chat("chat-default");
        body[field] = GatewayFixture.ProxyMaxOutputTokens + 1;
        var r = await fx.Proxy().PostAsJsonAsync(Path, body);
        await AssertError(r, HttpStatusCode.BadRequest, ErrorCodes.RequestTooLarge);

        body[field] = GatewayFixture.ProxyMaxOutputTokens;
        Assert.Equal(HttpStatusCode.OK, (await fx.Proxy().PostAsJsonAsync(Path, body)).StatusCode);
        body[field] = "lots";
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, body), HttpStatusCode.BadRequest, ErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Oversized_malformed_and_deeply_nested_bodies_are_refused_before_any_provider_call()
    {
        var before = fx.Outgoing.Count;
        var big = Chat("chat-default", user: new string('x', 1_100_000));
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, big), HttpStatusCode.RequestEntityTooLarge, ErrorCodes.RequestTooLarge);

        await AssertError(await fx.Proxy().PostAsync(Path, new StringContent("{not json", Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, ErrorCodes.InvalidRequest);
        await AssertError(await fx.Proxy().PostAsync(Path, new StringContent("[1]", Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, ErrorCodes.InvalidRequest);
        var deep = "{\"model\":\"chat-default\",\"x\":" + new string('[', 100) + new string(']', 100) + "}";
        await AssertError(await fx.Proxy().PostAsync(Path, new StringContent(deep, Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, ErrorCodes.InvalidRequest);
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, new { messages = Array.Empty<object>() }), HttpStatusCode.BadRequest, ErrorCodes.InvalidRequest);
        Assert.Equal(before, fx.Outgoing.Count);
    }

    [Theory]
    [InlineData("test-500", "server_error", 500)]
    [InlineData("test-429", "rate_limited", 429)]
    [InlineData("test-slow", "timeout", null)]
    public async Task A_failing_target_is_answered_with_503_provider_unavailable(string alias, string reason, int? providerStatus)
    {
        foreach (var stream in new[] { false, true })
        {
            var sw = Stopwatch.StartNew();
            var r = await fx.Proxy().PostAsJsonAsync(Path, Chat(alias, stream: stream));
            await AssertError(r, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
            var tollgate = (await Json(r))["error"]!["tollgate"]!;
            Assert.Equal(reason, (string?)tollgate["reason"]);
            Assert.Equal(providerStatus, (int?)tollgate["providerStatus"]);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"answered after {sw.Elapsed}"); // first-byte limit is 1.5 s in the tests
        }
    }

    [Fact]
    public async Task An_alias_without_a_target_is_answered_with_503()
    {
        await AssertError(await fx.Proxy().PostAsJsonAsync(Path, Chat("test-unrouted")), HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task A_rejection_by_the_provider_itself_is_passed_on_as_sent()
    {
        var r = await fx.Proxy().PostAsJsonAsync(Path, new { model = "chat-default", messages = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("missing_field", (string?)(await Json(r))["error"]!["code"]);
        Assert.Equal("simulated/fake-fast", r.Headers.GetValues("x-tollgate-served-by").Single());
    }

    [Fact]
    public async Task A_stream_that_breaks_midway_is_cut_rather_than_ended_normally()
    {
        var client = fx.Proxy();
        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(Chat("test-drop", stream: true)) };
        using var r = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var received = new StringBuilder();
        var failed = false;
        try
        {
            using var reader = new StreamReader(await r.Content.ReadAsStreamAsync());
            while (await reader.ReadLineAsync() is { } line) received.AppendLine(line);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { failed = true; }
        Assert.True(failed, "the client must see the stream fail");
        Assert.DoesNotContain("[DONE]", received.ToString());
        Assert.Contains("\"content\"", received.ToString());
    }

    private static string Text(IEnumerable<JsonObject> chunks) => string.Concat(chunks
        .Where(c => c["choices"] is JsonArray { Count: > 0 })
        .Select(c => (string?)c["choices"]![0]!["delta"]!["content"]));

    private async Task<(HttpResponseMessage Response, List<JsonObject> Chunks, bool Done)> StreamAsync(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(body) };
        var r = await fx.Proxy().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var chunks = new List<JsonObject>();
        var done = false;
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync());
        while (await reader.ReadLineAsync() is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            if (line == "data: [DONE]") { done = true; break; }
            chunks.Add(JsonNode.Parse(line[6..])!.AsObject());
        }
        return (r, chunks, done);
    }
}
