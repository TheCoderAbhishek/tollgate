using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tollgate.Core.Gateway;

/// <summary>
/// Token estimates, used where no provider count exists yet: admission (rate limits and budget reservations, FR-LM-02 and
/// FR-LM-07) and a stream that ended without usage (FR-AC-02). One token per started group of four characters, at least
/// one per message. It is the rule of the simulated provider, so tests can check reservations exactly; for real models it is
/// a rough estimate that the reported usage replaces.
/// </summary>
public static class TokenEstimate
{
    public static int Of(string text) => Math.Max(1, (text.Length + 3) / 4);

    /// <summary>Estimated output tokens of text received so far; zero when nothing was received.</summary>
    public static int OfOutput(int chars) => chars <= 0 ? 0 : (chars + 3) / 4;

    /// <summary>What the gateway knows of a prompt without storing it (FR-AC-06): estimated tokens, characters and SHA-256.</summary>
    public static PromptFacts Prompt(JsonNode? messages)
    {
        var tokens = 0;
        var chars = 0;
        if (messages is JsonArray list)
        {
            foreach (var message in list)
            {
                var text = Text(message?["content"]);
                tokens += Of(text);
                chars += text.Length;
            }
        }
        var canonical = messages is null ? "" : messages.ToJsonString(JsonSerializerOptions.Default);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return new PromptFacts(tokens, chars, hash);
    }

    /// <summary>The text of a message content: a string, or the text parts of a content array.</summary>
    public static string Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.Select(p => p?["text"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : "")),
        _ => "",
    };
}

public readonly record struct PromptFacts(int Tokens, int Chars, string Sha256);

/// <summary>Budgets run for a calendar month in UTC (FR-LM-04).</summary>
public static class BillingPeriod
{
    public static DateTimeOffset StartOf(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public static DateTimeOffset NextStart(DateTimeOffset at) => StartOf(at).AddMonths(1);

    /// <summary>Budget amounts: limits are kept in cents, spend to 6 decimal places like costs (NFR-20).</summary>
    public static string Usd(decimal amount, int decimals) =>
        amount.ToString(decimals == 2 ? "0.00" : "0.000000", CultureInfo.InvariantCulture);
}
