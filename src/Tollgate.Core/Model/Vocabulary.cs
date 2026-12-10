namespace Tollgate.Core.Model;

/// <summary>The three console roles of FR-AD-01. Stored in lower case; JWT role claims use these names.</summary>
public enum UserRole { Administrator, Finance, Security }

public static class Roles
{
    public const string Administrator = nameof(UserRole.Administrator);
    public const string Finance = nameof(UserRole.Finance);
    public const string Security = nameof(UserRole.Security);
}

/// <summary>Outcomes of the ledger (requests.outcome), enforced by a check constraint.</summary>
public static class Outcomes
{
    public const string Completed = "completed";
    public const string InvalidKey = "invalid_key";
    public const string ModelNotAllowed = "model_not_allowed";
    public const string RequestTooLarge = "request_too_large";
    public const string RateLimited = "rate_limited";
    public const string BudgetExceeded = "budget_exceeded";
    public const string Blocked = "blocked";
    public const string GuardrailUnavailable = "guardrail_unavailable";
    public const string ProviderUnavailable = "provider_unavailable";
    public const string ProviderError = "provider_error";
    public const string ClientDisconnected = "client_disconnected";
    /// <summary>The body is not valid for the gateway (not a JSON object, no model, a field of the wrong type). Added on Day 3.</summary>
    public const string InvalidRequest = "invalid_request";
    /// <summary>An error inside the gateway (500), or the policy of a key not loaded yet. Added on Day 3.</summary>
    public const string GatewayError = "gateway_error";

    public static readonly IReadOnlyList<string> All =
    [
        Completed, InvalidKey, ModelNotAllowed, RequestTooLarge, RateLimited, BudgetExceeded, Blocked,
        GuardrailUnavailable, ProviderUnavailable, ProviderError, ClientDisconnected, InvalidRequest, GatewayError,
    ];

    /// <summary>Requests the gateway refused itself, before any provider was called.</summary>
    public static readonly IReadOnlySet<string> Refused = new HashSet<string>
    {
        InvalidKey, ModelNotAllowed, RequestTooLarge, InvalidRequest, RateLimited, BudgetExceeded, Blocked,
    };
}

/// <summary>Stable error codes of the proxy API (PRD section 6, request lifecycle). Clients branch on these.</summary>
public static class ErrorCodes
{
    public const string InvalidApiKey = "invalid_api_key";
    /// <summary>The body is not a JSON object, or a field the gateway reads has the wrong type.</summary>
    public const string InvalidRequest = "invalid_request";
    public const string ModelNotAllowed = "model_not_allowed";
    public const string RequestTooLarge = "request_too_large";
    public const string RateLimitExceeded = "rate_limit_exceeded";
    public const string BudgetExceeded = "budget_exceeded";
    public const string GuardrailBlocked = "guardrail_blocked";
    public const string GuardrailUnavailable = "guardrail_unavailable";
    public const string ProviderUnavailable = "provider_unavailable";
    /// <summary>The ledger buffer is full (the database has been unavailable for a while): 503 until it drains. Added on Day 3.</summary>
    public const string LedgerUnavailable = "ledger_unavailable";
}

/// <summary>Actions written to audit_events. Dotted names group by subject in the console.</summary>
public static class AuditActions
{
    public const string SignIn = "sign_in";
    public const string SignInFailed = "sign_in.failed";
    public const string TeamCreated = "team.created";
    public const string ApplicationCreated = "application.created";
    public const string KeyCreated = "key.created";
    public const string KeyRotated = "key.rotated";
    public const string KeyRevoked = "key.revoked";
    public const string DemoSeeded = "demo.seeded";
    public const string BudgetCreated = "budget.created";
    public const string BudgetUpdated = "budget.updated";
    /// <summary>A budget reached its warning percentage or 100% in the current month (FR-LM-06). Written by the gateway as "system".</summary>
    public const string BudgetWarning = "budget.warning";
    /// <summary>A policy's limits, allowed models, guardrail settings or logging changed (US-12: the change of mode is audited).</summary>
    public const string PolicyUpdated = "policy.updated";
    public const string SignOut = "sign_out";
    /// <summary>An old refresh token was presented after its grace window: it was copied, and the session was ended.</summary>
    public const string SessionReuse = "session.reuse_detected";
    public const string UserInvited = "user.invited";
    public const string InvitationResent = "user.invitation_resent";
    public const string InvitationCancelled = "user.invitation_cancelled";
    /// <summary>The invitee proved the address and set a password.</summary>
    public const string UserActivated = "user.activated";
    /// <summary>Role, name or the disabled state changed.</summary>
    public const string UserUpdated = "user.updated";
    public const string PasswordResetRequested = "password.reset_requested";
    public const string PasswordReset = "password.reset";
    public const string EmailFailed = "email.failed";
}
