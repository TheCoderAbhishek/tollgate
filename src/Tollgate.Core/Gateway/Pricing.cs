using System.Globalization;

namespace Tollgate.Core.Gateway;

/// <summary>Cost arithmetic. Money is decimal end to end and kept to 6 decimal places (NFR-20).</summary>
public static class Pricing
{
    public static decimal Cost(TokenUsage usage, ModelPriceView price) =>
        Math.Round((usage.PromptTokens * price.InputPerMTok + usage.CompletionTokens * price.OutputPerMTok) / 1_000_000m, 6, MidpointRounding.AwayFromZero);

    public static string Format(decimal usd) => usd.ToString("0.000000", CultureInfo.InvariantCulture);
}
