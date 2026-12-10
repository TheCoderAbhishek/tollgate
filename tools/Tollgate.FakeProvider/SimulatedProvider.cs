using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Tollgate.FakeProvider;

public sealed class FakeProviderOptions
{
    public const string Section = "FakeProvider";
    /// <summary>Delay before the answer of fake-fast and fake-echo. The load test subtracts it to get the added latency.</summary>
    public int LatencyMs { get; set; } = 50;
    /// <summary>Interval between stream chunks.</summary>
    public int ChunkIntervalMs { get; set; } = 20;
    /// <summary>Time to the first byte of fake-slow; beyond the gateway's 30-second first-byte limit.</summary>
    public int SlowFirstByteMs { get; set; } = 35_000;
    /// <summary>When set, every call must carry it as a bearer token, like a real provider credential.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>
/// The models of PRD section 18.2. Behaviour is chosen by the model name, so every failure is reproducible.
/// Token counts follow one documented rule, <see cref="Tokens.Count"/>, so tests can compute the expected usage exactly.
/// </summary>
public static class Models
{
    public const string Fast = "fake-fast", Echo = "fake-echo", Slow = "fake-slow", Error500 = "fake-500", Error429 = "fake-429", Drop = "fake-drop";
    public static readonly string[] All = [Fast, Echo, Slow, Error500, Error429, Drop];

    /// <summary>The fixed answer of fake-fast, fake-slow and fake-drop.</summary>
    public const string FixedAnswer = "This is a simulated answer from the Tollgate test provider. It has a fixed text and known token counts.";
}

/// <summary>
/// The token rule of the simulated provider: one token per started group of four characters of each message, at least one.
/// It is not a real tokenizer; it only has to be exact and known.
/// </summary>
public static class Tokens
{
    public static int Count(string text) => Math.Max(1, (text.Length + 3) / 4);
}

public static class SimulatedProvider
{
    private static long _counter;

    public static void Map(WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/v1/models", (HttpContext http, IOptions<FakeProviderOptions> o) =>
            Authorized(http, o.Value) ?? Results.Json(new
            {
                @object = "list",
                data = Models.All.Select(m => new { id = m, @object = "model", created = 1_764_547_200, owned_by = "tollgate-simulated" }),
            }));
        app.MapPost("/v1/chat/completions", ChatAsync);
    }

    private static async Task ChatAsync(HttpContext http, IOptions<FakeProviderOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        if (Authorized(http, o) is { } denied) { await denied.ExecuteAsync(http); return; }

        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, ct);
        var raw = buffer.ToArray();
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null) { await Error(http, 400, "The body is not a JSON object.", "invalid_request_error", "invalid_json"); return; }

        // tests use these to prove what left the gateway without the provider storing anything
        http.Response.Headers["x-simulated-request-sha256"] = Convert.ToHexStringLower(SHA256.HashData(raw));
        http.Response.Headers["x-simulated-received-keys"] = string.Join(",", body.Select(p => p.Key).Order(StringComparer.Ordinal));

        var model = body["model"]?.GetValue<string>();
        if (body["messages"] is not JsonArray messages || messages.Count == 0 || string.IsNullOrEmpty(model))
        {
            await Error(http, 400, "'model' and a non-empty 'messages' array are required.", "invalid_request_error", "missing_field");
            return;
        }
        if (!Models.All.Contains(model))
        {
            await Error(http, 404, $"The model '{model}' does not exist. Models: {string.Join(", ", Models.All)}.", "invalid_request_error", "model_not_found");
            return;
        }

        var stream = body["stream"]?.GetValue<bool>() == true;
        var includeUsage = body["stream_options"]?["include_usage"]?.GetValue<bool>() == true;
        var maxTokens = (body["max_completion_tokens"] ?? body["max_tokens"])?.GetValue<int>();
        var promptTokens = messages.Sum(m => Tokens.Count(Text(m?["content"])));

        switch (model)
        {
            case Models.Error500:
                await Error(http, 500, "Simulated server error.", "server_error", "simulated_server_error");
                return;
            case Models.Error429:
                http.Response.Headers.RetryAfter = "2";
                await Error(http, 429, "Simulated rate limit. Retry after 2 seconds.", "rate_limit_error", "rate_limit_exceeded");
                return;
            case Models.Slow:
                await Task.Delay(o.SlowFirstByteMs, ct);
                break;
            default:
                if (o.LatencyMs > 0) await Task.Delay(o.LatencyMs, ct);
                break;
        }

        var answer = model == Models.Echo
            ? string.Join("\n", messages.Where(m => m?["role"]?.GetValue<string>() is "user" or "tool").Select(m => Text(m?["content"])))
            : Models.FixedAnswer;
        var finish = "stop";
        if (maxTokens is > 0 && Tokens.Count(answer) > maxTokens)
        {
            answer = answer[..Math.Min(answer.Length, maxTokens.Value * 4)];
            finish = "length";
        }
        var usage = new JsonObject
        {
            ["prompt_tokens"] = promptTokens,
            ["completion_tokens"] = Tokens.Count(answer),
            ["total_tokens"] = promptTokens + Tokens.Count(answer),
        };
        var id = $"chatcmpl-sim-{Interlocked.Increment(ref _counter):D6}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (!stream)
        {
            if (model == Models.Drop) { http.Abort(); return; }
            await http.Response.WriteAsJsonAsync(new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion", ["created"] = created, ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = answer },
                    ["finish_reason"] = finish,
                }),
                ["usage"] = usage,
            }, ct);
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        JsonObject Chunk(JsonObject delta, string? finishReason) => new()
        {
            ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason }),
        };
        await Send(http, Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null), ct);
        var pieces = Pieces(answer).ToList();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (model == Models.Drop && i == 5)
            {
                // the connection dies where the next chunk was due, so the five sent are on the wire before the reset
                if (o.ChunkIntervalMs > 0) await Task.Delay(o.ChunkIntervalMs, ct);
                http.Abort();
                return;
            }
            if (o.ChunkIntervalMs > 0) await Task.Delay(o.ChunkIntervalMs, ct);
            await Send(http, Chunk(new JsonObject { ["content"] = pieces[i] }, null), ct);
        }
        if (model == Models.Drop) { http.Abort(); return; }
        await Send(http, Chunk([], finish), ct);
        if (includeUsage)
            await Send(http, new JsonObject { ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model, ["choices"] = new JsonArray(), ["usage"] = usage }, ct);
        await http.Response.WriteAsync("data: [DONE]\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }

    /// <summary>Words with their leading space, so that the pieces join back to the exact answer.</summary>
    internal static IEnumerable<string> Pieces(string text)
    {
        var start = 0;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == ' ')
            {
                yield return text[start..i];
                start = i;
            }
        }
    }

    /// <summary>Message content is a string or an array of parts; only text parts count.</summary>
    private static string Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.Select(p => p?["type"]?.GetValue<string>() == "text" ? p["text"]?.GetValue<string>() : null)),
        _ => "",
    };

    private static async Task Send(HttpContext http, JsonObject chunk, CancellationToken ct)
    {
        await http.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }

    private static IResult? Authorized(HttpContext http, FakeProviderOptions o)
    {
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
        // a virtual key must never reach a provider (FR-RT-06): refuse it loudly, so a test catches the leak
        if (token.StartsWith("tg_", StringComparison.Ordinal))
            return ErrorResult(401, "A Tollgate virtual key reached the provider. The gateway must replace client credentials.", "authentication_error", "virtual_key_forwarded");
        if (!string.IsNullOrEmpty(o.ApiKey) && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(o.ApiKey)))
            return ErrorResult(401, "Missing or wrong provider key.", "authentication_error", "invalid_api_key");
        return null;
    }

    private static IResult ErrorResult(int status, string message, string type, string code) =>
        Results.Json(new { error = new { message, type, code, param = (string?)null } }, statusCode: status);

    private static Task Error(HttpContext http, int status, string message, string type, string code) =>
        ErrorResult(status, message, type, code).ExecuteAsync(http);
}
