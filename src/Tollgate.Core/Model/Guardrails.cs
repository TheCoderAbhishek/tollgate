namespace Tollgate.Core.Model;

public enum GuardrailMode { Off, Shadow, Enforce }

/// <summary>Closed: refuse with 503 when the guardrail cannot run. Open: forward and record the failure (FR-GR-08).</summary>
public enum FailureMode { Closed, Open }

public enum SecretAction { Replace, Block }

public sealed record SecretsSettings
{
    public GuardrailMode Mode { get; init; } = GuardrailMode.Enforce;
    public SecretAction Action { get; init; } = SecretAction.Replace;
    public FailureMode OnError { get; init; } = FailureMode.Closed;
}

public sealed record PiiSettings
{
    public GuardrailMode Mode { get; init; } = GuardrailMode.Enforce;
    public FailureMode OnError { get; init; } = FailureMode.Closed;
    public List<string> Entities { get; init; } = [.. PiiEntities.All];
}

public sealed record InjectionSettings
{
    public GuardrailMode Mode { get; init; } = GuardrailMode.Shadow;
    public decimal Threshold { get; init; } = 0.80m;
    public FailureMode OnError { get; init; } = FailureMode.Open;
}

/// <summary>The guardrail part of a policy, stored as JSON. Defaults are those of the PRD default policy (section 13).</summary>
public sealed record GuardrailSettings
{
    public SecretsSettings Secrets { get; init; } = new();
    public PiiSettings Pii { get; init; } = new();
    public InjectionSettings Injection { get; init; } = new();

    public static GuardrailSettings Default() => new();
}

public static class PiiEntities
{
    public const string Email = "EMAIL", Phone = "PHONE", Iban = "IBAN", Card = "CARD", Ip = "IP", Person = "PERSON";
    public static readonly IReadOnlyList<string> All = [Email, Phone, Iban, Card, Ip, Person];
}

/// <summary>Allowed values of guardrail_events, enforced by check constraints.</summary>
public static class GuardrailNames
{
    public const string Secrets = "secrets", Pii = "pii", Injection = "injection";
    public static readonly IReadOnlyList<string> All = [Secrets, Pii, Injection];
    public static readonly IReadOnlyList<string> Actions = ["replaced", "flagged", "blocked", "error"];
    public static readonly IReadOnlyList<string> Modes = ["off", "shadow", "enforce"];
}
