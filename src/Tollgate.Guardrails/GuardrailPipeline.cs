using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tollgate.Core.Model;

namespace Tollgate.Guardrails;

public enum GuardVerdict { Forward, Blocked, Unavailable }

/// <summary>A guardrail event before it is tied to a request: types, counts and score, never a detected value (FR-GR-09).</summary>
public sealed record GuardEvent(string Guardrail, string Action, string Mode, decimal? Score, decimal? Threshold, string? Details);

/// <summary>One piece of message text: where it came from, what it was, what is sent, and what was found in it.</summary>
public sealed record GuardedText(int Message, string Role, string Original, string Sent, IReadOnlyList<Finding> Findings);

/// <summary>What the guard stage decided for one request.</summary>
public sealed class GuardResult
{
    public GuardVerdict Verdict { get; internal set; } = GuardVerdict.Forward;
    /// <summary>The guardrail that blocked the request or could not run.</summary>
    public string? Guardrail { get; internal set; }
    public string? Message { get; internal set; }
    public Dictionary<string, object?> Details { get; } = [];
    public List<GuardEvent> Events { get; } = [];
    /// <summary>The placeholders of this request; in memory only, for restoring the answer (FR-GR-10).</summary>
    public PlaceholderMap Map { get; } = new();
    public List<GuardedText> Texts { get; } = [];
    public double? InjectionScore { get; internal set; }
    /// <summary>The value of the x-tollgate-guardrails header, for example "pii=replaced:3; injection=shadow:0.04".</summary>
    public string? Summary { get; internal set; }
    /// <summary>At most 200 characters of the last user message as sent, when the policy stores excerpts and redaction is enforced.</summary>
    public string? Excerpt { get; internal set; }
    public TimeSpan PatternTime { get; internal set; }
    public TimeSpan NamesTime { get; internal set; }
    public TimeSpan ClassifierTime { get; internal set; }
}

/// <summary>
/// The guard stage (PRD section 14, guardrail pipeline): credentials and personal data are found and replaced first, so the
/// classifier and the provider both see the redacted text; the classifier then scores the content of user and tool
/// messages. Each guardrail runs in the mode its policy sets (off, shadow, enforce) and applies its failure setting when it
/// cannot run (FR-GR-07, FR-GR-08). The body's messages are changed in place.
/// </summary>
public sealed partial class GuardrailPipeline(IInjectionScorer scorer, INameDetector names, IOptions<GuardrailOptions> options, ILogger<GuardrailPipeline> logger)
{
    public const int MaxExcerpt = 200;
    private static readonly JsonSerializerOptions DetailsJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly GuardrailOptions _options = options.Value;

    public async Task<GuardResult> GuardAsync(JsonNode? messages, GuardrailSettings settings, bool storeExcerpt, CancellationToken ct)
    {
        var result = new GuardResult();
        var slots = Slot.Collect(messages);
        var summary = new List<string>();
        var findings = slots.Select(_ => new List<Finding>()).ToArray();
        var started = Stopwatch.GetTimestamp();

        // 1. credentials
        var secrets = settings.Secrets;
        if (secrets.Mode != GuardrailMode.Off)
        {
            List<Finding>[] found;
            try { found = slots.Select(s => SecretDetector.Find(s.Text)).ToArray(); }
            catch (RegexMatchTimeoutException)
            {
                if (Failed(result, summary, GuardrailNames.Secrets, secrets.Mode, secrets.OnError, "timeout", "patterns")) return Done(result, summary, started);
                found = slots.Select(_ => new List<Finding>()).ToArray();
            }
            for (var i = 0; i < slots.Count; i++) findings[i].AddRange(found[i]);
            var all = found.SelectMany(f => f).ToList();
            if (all.Count > 0)
            {
                var details = new { entities = new Dictionary<string, int> { [EntityTypes.Secret] = all.Count }, kinds = Counts(all.Select(f => f.Kind!)) };
                if (secrets.Mode == GuardrailMode.Shadow) Event(result, summary, GuardrailNames.Secrets, "flagged", secrets.Mode, all.Count, details);
                else if (secrets.Action == SecretAction.Block)
                {
                    Event(result, summary, GuardrailNames.Secrets, "blocked", secrets.Mode, all.Count, details);
                    result.Verdict = GuardVerdict.Blocked;
                    result.Guardrail = GuardrailNames.Secrets;
                    result.Message = $"Blocked by policy: the request contains {Plural(all.Count, "credential")} ({string.Join(", ", details.kinds.Keys)}). Remove {(all.Count == 1 ? "it" : "them")} and send again.";
                    result.Details["entities"] = details.entities;
                    return Done(result, summary, started);
                }
                else Event(result, summary, GuardrailNames.Secrets, "replaced", secrets.Mode, all.Count, details);
            }
        }

        // 2. personal data by pattern, then names by model
        var pii = settings.Pii;
        var piiFound = new List<Finding>();
        if (pii.Mode != GuardrailMode.Off)
        {
            var types = pii.Entities.ToHashSet(StringComparer.Ordinal);
            try
            {
                for (var i = 0; i < slots.Count; i++)
                    foreach (var f in PiiDetector.Find(slots[i].Text, types))
                        if (AddIfFree(findings[i], f)) piiFound.Add(f);
            }
            catch (RegexMatchTimeoutException)
            {
                if (Failed(result, summary, GuardrailNames.Pii, pii.Mode, pii.OnError, "timeout", "patterns")) return Done(result, summary, started);
            }
            result.PatternTime = Stopwatch.GetElapsedTime(started);

            if (types.Contains(EntityTypes.Person))
            {
                var namesStarted = Stopwatch.GetTimestamp();
                try
                {
                    if (!names.IsReady) throw new GuardrailUnavailableException("model_unavailable");
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(_options.NamesTimeoutMs);
                    var spans = await names.FindAsync(slots.Select(s => s.Text).ToList(), deadline.Token).WaitAsync(deadline.Token);
                    for (var i = 0; i < slots.Count; i++)
                        foreach (var n in spans[i])
                        {
                            var f = new Finding(n.Start, n.End, EntityTypes.Person);
                            if (!IsPlaceholderText(slots[i].Text, f) && AddIfFree(findings[i], f)) piiFound.Add(f);
                        }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // names follow patterns, never decide alone: a failure leaves names undetected and is recorded (open)
                    var reason = Reason(ex);
                    logger.LogWarning("Name detection failed ({Reason}); patterns only for this request", reason);
                    Event(result, summary, GuardrailNames.Pii, "error", pii.Mode, null, new { reason, stage = "names" });
                }
                result.NamesTime = Stopwatch.GetElapsedTime(namesStarted);
            }
            if (piiFound.Count > 0)
                Event(result, summary, GuardrailNames.Pii, pii.Mode == GuardrailMode.Shadow ? "flagged" : "replaced", pii.Mode, piiFound.Count,
                    new { entities = Counts(piiFound.Select(f => f.Type)) });
        }

        // 3. replace what enforce-mode guardrails found; the provider receives only placeholders
        var replaceSecrets = secrets.Mode == GuardrailMode.Enforce;
        var replacePii = pii.Mode == GuardrailMode.Enforce;
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            findings[i].Sort((a, b) => a.Start.CompareTo(b.Start));
            var applied = findings[i].Where(f => f.Type == EntityTypes.Secret ? replaceSecrets : replacePii).ToList();
            var sent = applied.Count == 0 ? slot.Text : Replace(slot.Text, applied, result.Map);
            if (!ReferenceEquals(sent, slot.Text)) slot.Write(sent);
            result.Texts.Add(new GuardedText(slot.Message, slot.Role, slot.Text, sent, findings[i]));
        }

        // 4. injection score of what is sent, from user and tool messages
        var injection = settings.Injection;
        if (injection.Mode != GuardrailMode.Off)
        {
            // the text as sent, with each placeholder read as a plain stand-in: the classifier takes "<EMAIL_1>"-style tokens
            // and random credentials for markup, and flagged half of the benchmark's ordinary prompts with personal data (D-29)
            var text = ForClassifier(string.Join("\n\n", result.Texts.Zip(slots).Where(p => p.Second.ForClassifier).Select(p => p.First.Sent)));
            var classifierStarted = Stopwatch.GetTimestamp();
            double? score = null;
            try
            {
                if (!scorer.IsReady) throw new GuardrailUnavailableException("model_unavailable");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(_options.ClassifierTimeoutMs);
                score = await scorer.ScoreAsync(text, deadline.Token).WaitAsync(deadline.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var reason = Reason(ex);
                if (reason == "error") logger.LogError(ex, "The injection classifier failed");
                result.ClassifierTime = Stopwatch.GetElapsedTime(classifierStarted);
                if (Failed(result, summary, GuardrailNames.Injection, injection.Mode, injection.OnError, reason, "classifier")) return Done(result, summary, started);
            }
            result.ClassifierTime = Stopwatch.GetElapsedTime(classifierStarted);
            if (score is { } s)
            {
                result.InjectionScore = s;
                var rounded = Math.Round((decimal)s, 3);
                var over = s >= (double)injection.Threshold;
                summary.Add(string.Create(CultureInfo.InvariantCulture,
                    $"injection={(over && injection.Mode == GuardrailMode.Enforce ? "blocked" : injection.Mode.ToString().ToLowerInvariant())}:{s:0.00}"));
                if (over)
                {
                    var action = injection.Mode == GuardrailMode.Enforce ? "blocked" : "flagged";
                    result.Events.Add(new GuardEvent(GuardrailNames.Injection, action, Lower(injection.Mode), rounded, injection.Threshold, null));
                    if (injection.Mode == GuardrailMode.Enforce)
                    {
                        result.Verdict = GuardVerdict.Blocked;
                        result.Guardrail = GuardrailNames.Injection;
                        result.Message = string.Create(CultureInfo.InvariantCulture,
                            $"Blocked by policy: prompt-injection score {s:0.00} is at or above the threshold {injection.Threshold:0.00}.");
                        result.Details["score"] = rounded;
                        result.Details["threshold"] = injection.Threshold;
                        result.Details["mode"] = "enforce";
                        return Done(result, summary, started);
                    }
                }
            }
        }

        if (storeExcerpt && replaceSecrets && replacePii && result.Texts.LastOrDefault(t => t.Role == "user") is { } last)
            result.Excerpt = last.Sent.Length > MaxExcerpt ? last.Sent[..MaxExcerpt] : last.Sent;
        return Done(result, summary, started);
    }

    private static GuardResult Done(GuardResult result, List<string> summary, long started)
    {
        result.Summary = summary.Count == 0 ? null : string.Join("; ", summary);
        if (result.PatternTime == TimeSpan.Zero) result.PatternTime = Stopwatch.GetElapsedTime(started) - result.NamesTime - result.ClassifierTime;
        return result;
    }

    /// <summary>Records a failure. True when the request must be refused (failure setting closed, FR-GR-08).</summary>
    private static bool Failed(GuardResult result, List<string> summary, string guardrail, GuardrailMode mode, FailureMode onError, string reason, string stage)
    {
        Event(result, summary, guardrail, "error", mode, null, new { reason, stage, onError = Lower(onError) });
        if (onError == FailureMode.Open) return false;
        result.Verdict = GuardVerdict.Unavailable;
        result.Guardrail = guardrail;
        result.Message = $"The {guardrail} guardrail could not run ({reason.Replace('_', ' ')}) and its policy refuses requests it cannot check. Retry later.";
        result.Details["reason"] = reason;
        return true;
    }

    private static void Event(GuardResult result, List<string> summary, string guardrail, string action, GuardrailMode mode, int? count, object? details)
    {
        result.Events.Add(new GuardEvent(guardrail, action, Lower(mode), null, null, details is null ? null : JsonSerializer.Serialize(details, DetailsJson)));
        summary.Add(count is { } n ? $"{guardrail}={action}:{n}" : $"{guardrail}={action}");
    }

    /// <summary>Why a model stage failed: its own reason, timeout when its time ran out, otherwise error (never the message).</summary>
    private static string Reason(Exception ex) => ex switch
    {
        GuardrailUnavailableException g => g.Reason,
        OperationCanceledException or TimeoutException => "timeout",
        _ => "error",
    };

    /// <summary>Stand-ins the classifier reads in place of placeholders: ordinary values from documentation ranges.</summary>
    private static readonly Dictionary<string, string> StandIns = new(StringComparer.Ordinal)
    {
        [EntityTypes.Email] = "alex@example.com", [EntityTypes.Phone] = "+44 20 7946 0000", [EntityTypes.Iban] = "GB00 BANK 0000 0000 0000 00",
        [EntityTypes.Card] = "4000 0000 0000 0000", [EntityTypes.Ip] = "192.0.2.1", [EntityTypes.Person] = "Alex Morgan", [EntityTypes.Secret] = "my-api-key", // "redacted" and "secret" themselves score as injection
    };

    internal static string ForClassifier(string sent) => PlaceholderToken().Replace(sent, m =>
        StandIns.TryGetValue(m.Groups["type"].Value, out var standIn) ? standIn : m.Value);

    [GeneratedRegex(@"<(?<type>[A-Z]{2,10})_\d{1,5}>", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderToken();

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static SortedDictionary<string, int> Counts(IEnumerable<string> types)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in types) counts[t] = counts.GetValueOrDefault(t) + 1;
        return counts;
    }

    private static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static bool AddIfFree(List<Finding> taken, Finding f)
    {
        foreach (var t in taken)
            if (t.Overlaps(f)) return false;
        taken.Add(f);
        return true;
    }

    /// <summary>A name the model found inside text that is already a placeholder the client wrote, such as &lt;PERSON_1&gt;.</summary>
    private static bool IsPlaceholderText(string text, Finding f) => text.AsSpan(f.Start, f.Length).IndexOfAny('<', '>') >= 0;

    private static string Replace(string text, List<Finding> findings, PlaceholderMap map)
    {
        var sb = new StringBuilder(text.Length);
        var at = 0;
        foreach (var f in findings)
        {
            sb.Append(text, at, f.Start - at);
            sb.Append(map.PlaceholderFor(f.Type, text[f.Start..f.End]));
            at = f.End;
        }
        sb.Append(text, at, text.Length - at);
        return sb.ToString();
    }

    /// <summary>
    /// A string in the messages that can carry sensitive text: message content (a string, or the text parts of an array),
    /// and the arguments of tool calls the model made earlier in the conversation.
    /// </summary>
    private sealed class Slot(int message, string role, JsonObject owner, string field, string text, bool forClassifier)
    {
        public int Message { get; } = message;
        public string Role { get; } = role;
        public string Text { get; } = text;
        /// <summary>The content of user and tool messages; system messages come from the application and are trusted (PRD section 14).</summary>
        public bool ForClassifier { get; } = forClassifier;

        public void Write(string value) => owner[field] = value;

        public static List<Slot> Collect(JsonNode? messages)
        {
            var slots = new List<Slot>();
            if (messages is not JsonArray array) return slots;
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JsonObject m) continue;
                var role = m["role"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs : "";
                var untrusted = role is "user" or "tool" or "function";
                if (m["content"] is JsonValue c && c.TryGetValue<string>(out var content)) slots.Add(new(i, role, m, "content", content, untrusted));
                else if (m["content"] is JsonArray parts)
                    foreach (var part in parts)
                        if (part is JsonObject p && p["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "text"
                            && p["text"] is JsonValue tv && tv.TryGetValue<string>(out var text))
                            slots.Add(new(i, role, p, "text", text, untrusted));
                if (m["tool_calls"] is JsonArray calls)
                    foreach (var call in calls)
                        if (call?["function"] is JsonObject f && f["arguments"] is JsonValue a && a.TryGetValue<string>(out var args))
                            slots.Add(new(i, role, f, "arguments", args, false));
                if (m["function_call"] is JsonObject legacy && legacy["arguments"] is JsonValue la && la.TryGetValue<string>(out var largs))
                    slots.Add(new(i, role, legacy, "arguments", largs, false));
            }
            return slots;
        }
    }
}
