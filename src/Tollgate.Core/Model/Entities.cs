namespace Tollgate.Core.Model;

// Tables of PRD section 13. Identifiers are UUID version 7, so they sort by creation time.
// Money is decimal (numeric in PostgreSQL); no floating-point type ever holds an amount.

/// <summary>
/// A console account. Applications never sign in; they use virtual keys. Accounts are invite-only (D-60): an administrator
/// invites an address with a role, and the account becomes active when the invitee proves the address and sets a password.
/// </summary>
public sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Email { get; set; }
    public required string DisplayName { get; set; }
    public UserRole Role { get; set; }
    /// <summary>ASP.NET Core Identity password hash; null until the invitation is accepted. Demonstration users get a random, unknown password.</summary>
    public string? PasswordHash { get; set; }
    public int FailedSignIns { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? LastSignInAt { get; set; }
    public bool IsDemo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>When the owner of the address proved it (accepted the invitation). Null: invited, cannot sign in.</summary>
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    public Guid? InvitedById { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }
    /// <summary>A disabled account cannot sign in, and its sessions were ended when it was disabled.</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    public UserStatus Status => DisabledAt is not null ? UserStatus.Disabled : EmailVerifiedAt is null ? UserStatus.Invited : UserStatus.Active;
}

public enum UserStatus { Invited, Active, Disabled }

/// <summary>
/// A console session: one row per sign-in, holding the hash of its current refresh token (never the token). The refresh token
/// rotates on every use; presenting an older one outside the grace window means it was copied, and the session is ended.
/// </summary>
public sealed class UserSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    /// <summary>SHA-256 of the current refresh token, hex.</summary>
    public required string RefreshHash { get; set; }
    /// <summary>SHA-256 of the refresh token it replaced, accepted for a few seconds so two tabs refreshing at once both succeed.</summary>
    public string? PreviousHash { get; set; }
    public DateTimeOffset? RotatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }
    /// <summary>Absolute end: the session cannot be extended past this, however active.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
    /// <summary>"password" or "demo".</summary>
    public required string Method { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}

/// <summary>
/// A single-use proof of an address, sent by email as a link and a six-digit code (either works). Only hashes are stored:
/// the link token is 256 random bits (SHA-256), the code is keyed with HMAC so a copy of the database cannot be searched.
/// </summary>
public sealed class UserToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public TokenPurpose Purpose { get; set; }
    public required string TokenHash { get; set; }
    public required string CodeHash { get; set; }
    /// <summary>Wrong codes typed against this token; after five it is spent.</summary>
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

public enum TokenPurpose { Invitation, PasswordReset }

/// <summary>
/// The email outbox. A row says which message to send to whom, never its content: the link and code of an invitation or a
/// reset are made by the dispatcher at the moment of sending, so no usable secret is ever stored.
/// </summary>
public sealed class EmailMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public EmailKind Kind { get; set; }
    public EmailStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? LastError { get; set; }
    /// <summary>The relay's answer to the accepted message, for tracing a delivery.</summary>
    public string? ProviderMessageId { get; set; }
}

public enum EmailKind { Invitation, PasswordReset, PasswordChanged }
public enum EmailStatus { Pending, Sent, Failed }

/// <summary>A cost centre that owns applications and budgets.</summary>
public sealed class Team
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? CostCentre { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<Application> Applications { get; set; } = [];
}

/// <summary>A service, job or agent that calls models. Belongs to exactly one team (FR-KY-04).</summary>
public sealed class Application
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public Guid TeamId { get; set; }
    public Team? Team { get; set; }
    public Guid PolicyId { get; set; }
    public Policy? Policy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<VirtualKey> Keys { get; set; } = [];
}

/// <summary>A credential of one application. Only the SHA-256 hash and a 12-character display prefix are stored (FR-KY-02).</summary>
public sealed class VirtualKey
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ApplicationId { get; set; }
    public Application? Application { get; set; }
    public required string Name { get; set; }
    public required string KeyHash { get; set; }
    public required string KeyPrefix { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset? RotatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    /// <summary>Updated at most once a minute, to find unused keys.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    public KeyStatus StatusAt(DateTimeOffset now) =>
        RevokedAt is not null ? KeyStatus.Revoked
        : ExpiresAt is { } e && e <= now ? KeyStatus.Expired
        : KeyStatus.Active;
}

public enum KeyStatus { Active, Expired, Revoked }

/// <summary>Limits, allowed model aliases and guardrail settings. Limits are columns; guardrail settings are JSON because they will grow.</summary>
public sealed class Policy
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public List<string> AllowedModels { get; set; } = [];
    public int RequestsPerMinute { get; set; }
    public int TokensPerMinute { get; set; }
    public int MaxConcurrent { get; set; }
    public int MaxOutputTokens { get; set; }
    public GuardrailSettings Guardrails { get; set; } = GuardrailSettings.Default();
    public bool StoreExcerpt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>Optimistic concurrency: two people editing one policy cannot overwrite each other unseen.</summary>
    public int Version { get; set; }
}

/// <summary>A monthly limit in US dollars for a team or an application; exactly one of the two is set.</summary>
public sealed class Budget
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? TeamId { get; set; }
    public Guid? ApplicationId { get; set; }
    public decimal LimitUsd { get; set; }
    public BudgetMode Mode { get; set; } = BudgetMode.Hard;
    public int WarnAtPct { get; set; } = 80;
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum BudgetMode { Hard, Soft }

/// <summary>
/// An upstream provider. Its address is not stored here: base URLs come only from configuration
/// (Providers__{name}__BaseUrl), which is the allow-list of ADR-10 and FR-RT-05. SecretRef names the configuration
/// entry that holds the credential; no API ever returns a credential.
/// </summary>
public sealed class Provider
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public required string SecretRef { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One target of a model alias. Targets are tried in ascending Position (FR-RT-01).</summary>
public sealed class ModelRoute
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Alias { get; set; }
    public int Position { get; set; }
    public Guid ProviderId { get; set; }
    public Provider? Provider { get; set; }
    public required string Model { get; set; }
}

/// <summary>Price per million tokens for a provider and model, in force from EffectiveFrom (FR-AC-03).</summary>
public sealed class ModelPrice
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProviderId { get; set; }
    public Provider? Provider { get; set; }
    public required string Model { get; set; }
    public decimal InputPerMTok { get; set; }
    public decimal OutputPerMTok { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
}

/// <summary>The usage ledger: one row per request, rejected ones included. Never holds prompt or response text (ADR-09).</summary>
public sealed class RequestRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? TeamId { get; set; }
    public Guid? ApplicationId { get; set; }
    public Guid? VirtualKeyId { get; set; }
    public string? ModelAlias { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public required string Outcome { get; set; }
    public int HttpStatus { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public bool UsageEstimated { get; set; }
    public decimal CostUsd { get; set; }
    public int LatencyMs { get; set; }
    public int? UpstreamMs { get; set; }
    public int? TtfbMs { get; set; }
    /// <summary>Milliseconds from arrival until the request was admitted (authentication, limits, budget reservation).</summary>
    public int? AdmitMs { get; set; }
    /// <summary>Milliseconds spent in the guardrails.</summary>
    public int? GuardMs { get; set; }
    public int FallbackCount { get; set; }
    /// <summary>JSON array of the provider targets tried or skipped, in order, with the reason for leaving each (request view, S-05).</summary>
    public string? Attempts { get; set; }
    public string? PromptHash { get; set; }
    public int PromptChars { get; set; }
    public string? Excerpt { get; set; }
    public string? TraceId { get; set; }
}

/// <summary>A replacement, flag, block or failure of a guardrail. Details hold types and counts, never a detected value (FR-GR-09).</summary>
public sealed class GuardrailEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTimeOffset CreatedAt { get; set; }
    public Guid RequestId { get; set; }
    public Guid? TeamId { get; set; }
    public Guid? ApplicationId { get; set; }
    public required string Guardrail { get; set; }
    public required string Action { get; set; }
    public required string Mode { get; set; }
    public decimal? Score { get; set; }
    public decimal? Threshold { get; set; }
    public string? Details { get; set; }
}

/// <summary>Append-only history of administrative changes and sign-ins (FR-AD-03).</summary>
public sealed class AuditEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? ActorId { get; set; }
    /// <summary>The actor as shown in the console: an email address, a masked address for failed sign-ins, or "system".</summary>
    public required string ActorLabel { get; set; }
    public string? ActorRole { get; set; }
    public required string Action { get; set; }
    public string? TargetType { get; set; }
    public Guid? TargetId { get; set; }
    public string? TargetLabel { get; set; }
    /// <summary>JSON of the changed values before and after. Never a secret, hash or password.</summary>
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? Reason { get; set; }
    public string? SourceIp { get; set; }
    public string? UserAgent { get; set; }
}

/// <summary>Results of a benchmark or load-test run (FR-EV-01).</summary>
public sealed class BenchmarkRun
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTimeOffset CreatedAt { get; set; }
    public required string Kind { get; set; }
    public string? Commit { get; set; }
    public required string Metrics { get; set; }
    public bool GatePassed { get; set; }
}
