using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Tollgate.FakeProvider;

namespace Tollgate.UnitTests;

/// <summary>The simulated provider of PRD section 18.2 (FR-EV-04): same contract as a real one, every behaviour reproducible.</summary>
public class FakeProviderTests(FakeProviderTests.Factory factory) : IClassFixture<FakeProviderTests.Factory>
{
    public const string ProviderKey = "unit-test-provider-key";

    public sealed class Factory : WebApplicationFactory<FakeProviderMarker>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("FakeProvider:LatencyMs", "0");
            builder.UseSetting("FakeProvider:ChunkIntervalMs", "0");
            builder.UseSetting("FakeProvider:SlowFirstByteMs", "300");
            builder.UseSetting("FakeProvider:ApiKey", ProviderKey);
        }
    }

    private HttpClient Client(string? key = ProviderKey)
    {
        var c = factory.CreateClient();
        if (key is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return c;
    }

    private static object Body(string model, bool stream = false, bool includeUsage = false, int? maxTokens = null, string user = "Hello there, simulated provider.") => new Dictionary<string, object?>
    {
        ["model"] = model,
        ["messages"] = new object[] { new { role = "system", content = "Be brief." }, new { role = "user", content = user } },
        ["stream"] = stream,
        ["stream_options"] = includeUsage ? new { include_usage = true } : null,
        ["max_tokens"] = maxTokens,
        ["tools"] = new object[] { new { type = "function", function = new { name = "lookup" } } },
    };

    private static int ExpectedPromptTokens(string user = "Hello there, simulated provider.") => Tokens.Count("Be brief.") + Tokens.Count(user);

    [Fact]
    public async Task Fast_answers_with_the_fixed_text_and_exact_usage()
    {
        var r = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Fast));
        r.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("chat.completion", (string?)json["object"]);
        Assert.Equal(Models.FixedAnswer, (string?)json["choices"]![0]!["message"]!["content"]);
        Assert.Equal("stop", (string?)json["choices"]![0]!["finish_reason"]);
        Assert.Equal(ExpectedPromptTokens(), (int)json["usage"]!["prompt_tokens"]!);
        Assert.Equal(Tokens.Count(Models.FixedAnswer), (int)json["usage"]!["completion_tokens"]!);
        Assert.Equal((int)json["usage"]!["prompt_tokens"]! + (int)json["usage"]!["completion_tokens"]!, (int)json["usage"]!["total_tokens"]!);
        // unknown fields such as tools are received; the header lists what arrived without storing it
        Assert.Contains("tools", r.Headers.GetValues("x-simulated-received-keys").Single().Split(','));
    }

    [Fact]
    public async Task Echo_returns_the_user_content_it_received()
    {
        var r = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Echo, user: "Reply to <PERSON_1> at <EMAIL_1>."));
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("Reply to <PERSON_1> at <EMAIL_1>.", (string?)json["choices"]![0]!["message"]!["content"]);
    }

    [Fact]
    public async Task Max_tokens_cuts_the_answer_with_finish_reason_length()
    {
        var r = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Fast, maxTokens: 3));
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("length", (string?)json["choices"]![0]!["finish_reason"]);
        Assert.Equal(3, (int)json["usage"]!["completion_tokens"]!);
    }

    [Fact]
    public async Task A_stream_joins_back_to_the_answer_and_reports_usage_only_when_asked()
    {
        var (chunks, done) = await ReadStream(Body(Models.Fast, stream: true, includeUsage: true));
        Assert.True(done);
        Assert.Equal("assistant", (string?)chunks[0]["choices"]![0]!["delta"]!["role"]);
        var text = string.Concat(chunks.Where(c => c["choices"]!.AsArray().Count > 0).Select(c => (string?)c["choices"]![0]!["delta"]!["content"]));
        Assert.Equal(Models.FixedAnswer, text);
        var usage = chunks[^1];
        Assert.Empty(usage["choices"]!.AsArray());
        Assert.Equal(ExpectedPromptTokens(), (int)usage["usage"]!["prompt_tokens"]!);
        Assert.Equal("stop", (string?)chunks[^2]["choices"]![0]!["finish_reason"]);

        var (plain, _) = await ReadStream(Body(Models.Fast, stream: true));
        Assert.DoesNotContain(plain, c => c["usage"] is not null);
    }

    [Fact]
    public async Task Server_error_and_rate_limit_answer_in_the_openai_error_shape()
    {
        var e500 = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Error500));
        Assert.Equal(HttpStatusCode.InternalServerError, e500.StatusCode);
        Assert.Equal("server_error", (string?)JsonNode.Parse(await e500.Content.ReadAsStringAsync())!["error"]!["type"]);

        var e429 = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Error429));
        Assert.Equal(HttpStatusCode.TooManyRequests, e429.StatusCode);
        Assert.Equal("2", e429.Headers.GetValues("Retry-After").Single());
        Assert.Equal("rate_limit_exceeded", (string?)JsonNode.Parse(await e429.Content.ReadAsStringAsync())!["error"]!["code"]);
    }

    [Fact]
    public async Task Drop_closes_the_stream_after_five_chunks_without_usage_or_done()
    {
        // the test server discards buffered output on abort, so chunks are spaced out to be read before the connection drops
        using var spaced = factory.WithWebHostBuilder(b => b.UseSetting("FakeProvider:ChunkIntervalMs", "60"));
        var c = spaced.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ProviderKey);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(Body(Models.Drop, stream: true, includeUsage: true)) };
        using var r = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        var received = new StringBuilder();
        var failed = false;
        try
        {
            using var reader = new StreamReader(await r.Content.ReadAsStreamAsync());
            while (await reader.ReadLineAsync() is { } line) received.AppendLine(line);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { failed = true; }
        var text = received.ToString();
        Assert.True(failed, "the stream must end abnormally");
        Assert.DoesNotContain("[DONE]", text);
        Assert.DoesNotContain("\"usage\"", text);
        Assert.Equal(6, text.Split("data: ").Length - 1); // role chunk + five content chunks
    }

    [Fact]
    public async Task Slow_waits_before_the_first_byte()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Client().PostAsJsonAsync("/v1/chat/completions", Body(Models.Slow));
        r.EnsureSuccessStatusCode();
        Assert.True(sw.ElapsedMilliseconds >= 280, $"answered after {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task The_provider_key_is_required_and_a_virtual_key_is_refused()
    {
        var none = await Client(key: null).PostAsJsonAsync("/v1/chat/completions", Body(Models.Fast));
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);

        var leaked = await Client(key: "tg_" + new string('A', 43)).PostAsJsonAsync("/v1/chat/completions", Body(Models.Fast));
        Assert.Equal(HttpStatusCode.Unauthorized, leaked.StatusCode);
        Assert.Equal("virtual_key_forwarded", (string?)JsonNode.Parse(await leaked.Content.ReadAsStringAsync())!["error"]!["code"]);
    }

    [Fact]
    public async Task Unknown_models_and_bad_bodies_are_client_errors()
    {
        var unknown = await Client().PostAsJsonAsync("/v1/chat/completions", Body("gpt-unknown"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("model_not_found", (string?)JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!["error"]!["code"]);

        var bad = await Client().PostAsync("/v1/chat/completions", new StringContent("[1,2]", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Models_lists_every_simulated_model()
    {
        var json = JsonNode.Parse(await Client().GetStringAsync("/v1/models"))!;
        Assert.Equal(Models.All.Order(), json["data"]!.AsArray().Select(m => (string)m!["id"]!).Order());
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("12345678", 2)]
    public void Token_rule_is_one_per_started_group_of_four_characters(string text, int tokens) => Assert.Equal(tokens, Tokens.Count(text));

    private async Task<(List<JsonNode> Chunks, bool Done)> ReadStream(object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(body) };
        using var r = await Client().SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        r.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", r.Content.Headers.ContentType?.MediaType);
        var chunks = new List<JsonNode>();
        var done = false;
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync());
        while (await reader.ReadLineAsync() is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var data = line[6..];
            if (data == "[DONE]") { done = true; break; }
            chunks.Add(JsonNode.Parse(data)!);
        }
        return (chunks, done);
    }
}
