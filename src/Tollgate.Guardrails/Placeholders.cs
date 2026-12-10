using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tollgate.Guardrails;

/// <summary>
/// The placeholders of one request and the values they replaced (FR-GR-10, ADR-08). It lives in memory for the life of the
/// request and is then dropped: it is never logged, stored or serialised. Placeholders are typed and numbered, and the same
/// value receives the same placeholder within the request, so a model can still tell who is who. Credentials are never
/// restored: a secret that was replaced stays replaced in the answer.
/// </summary>
public sealed partial class PlaceholderMap
{
    /// <summary>The longest text the stream restorer holds back to recognise a placeholder split across chunks (FR-GR-05).</summary>
    public const int MaxHoldback = 24;

    private readonly Dictionary<(string Type, string Key), string> _byValue = [];
    private readonly Dictionary<string, string> _restore = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);

    /// <summary>Distinct values replaced in this request.</summary>
    public int Count => _byValue.Count;

    /// <summary>True when an answer may contain placeholders to restore.</summary>
    public bool HasRestorable => _restore.Count > 0;

    public string PlaceholderFor(string type, string value)
    {
        var key = (type, Normalise(type, value));
        if (_byValue.TryGetValue(key, out var existing)) return existing;
        var n = _counters[type] = _counters.GetValueOrDefault(type) + 1;
        var placeholder = $"<{type}_{n}>";
        _byValue[key] = placeholder;
        if (type != EntityTypes.Secret) _restore[placeholder] = value;
        return placeholder;
    }

    /// <summary>The text with every placeholder of this request replaced by its value. Unknown placeholders stay as they are.</summary>
    public string Restore(string text) => Restore(text, jsonEscape: false);

    /// <summary>As <see cref="Restore(string)"/>, for text inside a JSON string (tool-call arguments): values are escaped.</summary>
    public string Restore(string text, bool jsonEscape)
    {
        if (_restore.Count == 0 || !text.Contains('<', StringComparison.Ordinal)) return text;
        return Placeholder().Replace(text, m =>
            !_restore.TryGetValue(m.Value, out var value) ? m.Value
            : jsonEscape ? JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString()
            : value);
    }

    /// <summary>
    /// Where a placeholder may begin at the end of <paramref name="text"/>: the index of a trailing "&lt;", "&lt;EMA" or
    /// "&lt;EMAIL_1" within the last <see cref="MaxHoldback"/> characters, or the text length when nothing needs holding back.
    /// </summary>
    public static int PartialStart(string text)
    {
        var lt = text.LastIndexOf('<');
        if (lt < 0 || lt < text.Length - MaxHoldback) return text.Length;
        return PartialPlaceholder().IsMatch(text.AsSpan(lt)) ? lt : text.Length;
    }

    private static string Normalise(string type, string value) => type switch
    {
        EntityTypes.Email or EntityTypes.Ip => value.ToLowerInvariant(),
        EntityTypes.Iban or EntityTypes.Card => new string(value.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant(),
        EntityTypes.Phone => new string(value.Where(c => char.IsAsciiDigit(c) || c == '+').ToArray()),
        _ => value,
    };

    [GeneratedRegex(@"<[A-Z]{2,10}_\d{1,5}>", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^<[A-Z]{0,10}(?:_\d{0,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartialPlaceholder();
}

/// <summary>Restores placeholders in a whole chat completion (FR-GR-04): message content and tool-call arguments.</summary>
public static class ResponseRestorer
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The body with placeholders restored, or null when nothing changed (the original bytes are then sent as they are).</summary>
    public static byte[]? Restore(byte[] body, PlaceholderMap map)
    {
        if (!map.HasRestorable) return null;
        JsonObject? response;
        try { response = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return null; }
        if (response?["choices"] is not JsonArray choices) return null;
        var changed = false;
        foreach (var choice in choices)
            if (choice?["message"] is JsonObject message) changed |= RestoreMessage(message, map);
        return changed ? JsonSerializer.SerializeToUtf8Bytes(response, Relaxed) : null;
    }

    private static bool RestoreMessage(JsonObject message, PlaceholderMap map)
    {
        var changed = RestoreString(message, "content", map, jsonEscape: false);
        if (message["content"] is JsonArray parts)
            foreach (var part in parts)
                if (part is JsonObject p) changed |= RestoreString(p, "text", map, jsonEscape: false);
        if (message["tool_calls"] is JsonArray calls)
            foreach (var call in calls)
                if (call?["function"] is JsonObject f) changed |= RestoreString(f, "arguments", map, jsonEscape: true);
        if (message["function_call"] is JsonObject legacy) changed |= RestoreString(legacy, "arguments", map, jsonEscape: true);
        return changed;
    }

    private static bool RestoreString(JsonObject owner, string name, PlaceholderMap map, bool jsonEscape)
    {
        if (owner[name] is not JsonValue v || !v.TryGetValue<string>(out var text)) return false;
        var restored = map.Restore(text, jsonEscape);
        if (ReferenceEquals(restored, text) || restored == text) return false;
        owner[name] = restored;
        return true;
    }
}

/// <summary>
/// Restores placeholders in a stream of chat completion chunks (FR-GR-05). The content of each choice passes through a
/// small buffer: text that could be the start of a placeholder (at most <see cref="PlaceholderMap.MaxHoldback"/>
/// characters) waits for the next chunk. The buffer is emptied into the chunk that carries the finish reason, or into an
/// extra chunk before [DONE]. Chunks without a placeholder or a held-back tail pass through unchanged.
/// </summary>
public sealed class StreamRestorer(PlaceholderMap map)
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SortedDictionary<int, string> _pending = [];
    private JsonObject? _last;

    /// <summary>One event as it will be written ("data: ...\n\n"), rewritten if needed. [DONE] is preceded by any held-back text.</summary>
    public string Process(string eventText)
    {
        var lines = eventText.TrimEnd('\n').Split('\n');
        var dataIndex = Array.FindIndex(lines, l => l.StartsWith("data:", StringComparison.Ordinal));
        if (dataIndex < 0) return eventText;
        var data = lines[dataIndex][5..].TrimStart();
        if (data == "[DONE]") return (Flush() ?? "") + eventText;

        JsonObject? chunk;
        try { chunk = JsonNode.Parse(data) as JsonObject; }
        catch (JsonException) { return eventText; }
        if (chunk?["choices"] is not JsonArray choices || choices.Count == 0) return eventText;
        _last = chunk;

        var changed = false;
        foreach (var node in choices)
        {
            if (node is not JsonObject choice) continue;
            var index = choice["index"] is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : 0;
            var delta = choice["delta"] as JsonObject;
            var content = delta?["content"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : null;
            var finished = choice["finish_reason"] is JsonValue fv && fv.TryGetValue<string>(out _);
            _pending.TryGetValue(index, out var held);
            if (content is null && held is null) continue;
            if (held is null && !finished && !content!.Contains('<', StringComparison.Ordinal)) continue; // the common case: untouched

            var restored = map.Restore((held ?? "") + (content ?? ""));
            var split = finished ? restored.Length : PlaceholderMap.PartialStart(restored);
            if (split < restored.Length) _pending[index] = restored[split..];
            else _pending.Remove(index);
            var emit = restored[..split];
            if (content is null && emit.Length == 0) continue;
            if (delta is null) choice["delta"] = delta = [];
            delta["content"] = emit;
            changed = true;
        }
        if (!changed) return eventText;
        lines[dataIndex] = "data: " + chunk.ToJsonString(Relaxed);
        return string.Join('\n', lines) + "\n\n";
    }

    /// <summary>An extra event with the text still held back, or null when nothing is.</summary>
    public string? Flush()
    {
        if (_pending.Count == 0) return null;
        var choices = new JsonArray();
        foreach (var (index, text) in _pending)
            choices.Add(new JsonObject { ["index"] = index, ["delta"] = new JsonObject { ["content"] = text }, ["finish_reason"] = null });
        _pending.Clear();
        var chunk = new JsonObject();
        foreach (var field in new[] { "id", "object", "created", "model" })
            if (_last?[field] is { } value) chunk[field] = value.DeepClone();
        chunk["choices"] = choices;
        return "data: " + chunk.ToJsonString(Relaxed) + "\n\n";
    }
}
