using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tollgate.Core.Gateway;

namespace Tollgate.Routing;

/// <summary>Reads a server-sent event stream one event at a time: the lines up to the next blank line.</summary>
public sealed class SseReader(Stream stream)
{
    private readonly StreamReader _reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

    /// <summary>The lines of the next event, or null at the end of the stream.</summary>
    public async Task<List<string>?> ReadEventAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        while (await _reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (lines.Count > 0) return lines;
                continue;
            }
            lines.Add(line);
        }
        return lines.Count > 0 ? lines : null;
    }
}

/// <summary>What the stream rewriter made of one event. ContentChars counts the answer text, to estimate usage if none comes.</summary>
public readonly record struct RewrittenEvent(string? Text, bool IsDone, TokenUsage? Usage, int ContentChars = 0);

/// <summary>
/// Rewrites the events of a chat completions stream on their way to the client. Tollgate always asks the provider for usage;
/// when the client did not, the usage is read here and removed, so the client sees the stream it expects (FR-PX-07).
/// Events are passed on byte for byte unless they carry usage the client did not ask for.
/// </summary>
public static class StreamRewriter
{
    public static RewrittenEvent Rewrite(IReadOnlyList<string> lines, bool clientWantsUsage)
    {
        var dataLines = lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal)).ToList();
        if (dataLines.Count != 1) return new(Join(lines), false, null);

        var data = dataLines[0][5..].TrimStart();
        if (data == "[DONE]") return new(Join(lines), true, null);

        JsonObject? chunk;
        try { chunk = JsonNode.Parse(data) as JsonObject; }
        catch (JsonException) { chunk = null; }
        var chars = chunk is null ? 0 : Usage.ContentChars(chunk, "delta");
        if (chunk is null || !chunk.ContainsKey("usage")) return new(Join(lines), false, null, chars);

        var usage = Usage.From(chunk["usage"]);
        if (clientWantsUsage) return new(Join(lines), false, usage, chars);

        // the client did not ask: drop a usage-only chunk, or remove the field from a chunk that also has content
        if (chunk["choices"] is not JsonArray { Count: > 0 }) return new(null, false, usage, chars);
        chunk.Remove("usage");
        var rewritten = lines.Select(l => ReferenceEquals(l, dataLines[0]) ? "data: " + chunk.ToJsonString(Json.Relaxed) : l).ToList();
        return new(Join(rewritten), false, usage, chars);
    }

    private static string Join(IEnumerable<string> lines) => string.Join('\n', lines) + "\n\n";
}

public static class Usage
{
    /// <summary>The usage object of a response or chunk; null when absent or not a valid usage object.</summary>
    public static TokenUsage? From(JsonNode? usage)
    {
        if (usage is not JsonObject u) return null;
        return Int(u["prompt_tokens"]) is { } prompt && Int(u["completion_tokens"]) is { } completion ? new TokenUsage(prompt, completion) : null;
    }

    /// <summary>The usage of a whole non-streaming response body.</summary>
    public static TokenUsage? FromBody(byte[] body)
    {
        try { return From((JsonNode.Parse(body) as JsonObject)?["usage"]); }
        catch (JsonException) { return null; }
    }

    /// <summary>Characters of answer text in a response ("message") or a stream chunk ("delta").</summary>
    public static int ContentChars(JsonObject response, string part)
    {
        if (response["choices"] is not JsonArray choices) return 0;
        var chars = 0;
        foreach (var choice in choices)
            if (choice?[part]?["content"] is JsonValue v && v.TryGetValue<string>(out var text)) chars += text.Length;
        return chars;
    }

    /// <summary>Answer characters of a whole non-streaming response body.</summary>
    public static int ContentCharsOfBody(byte[] body)
    {
        try { return JsonNode.Parse(body) is JsonObject o ? ContentChars(o, "message") : 0; }
        catch (JsonException) { return 0; }
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 ? i : null;
}

public static class Json
{
    /// <summary>For bodies sent to providers and clients: no HTML escaping of non-ASCII text, which only makes bodies longer.</summary>
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
