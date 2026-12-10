using Tollgate.Core.Model;

namespace Tollgate.Core.Auth;

public enum SignInDecision { Succeeded, Failed, Locked }

/// <summary>
/// Lockout rule of PRD section 15: an account is locked for 15 minutes after 5 failed attempts. A success resets the count.
/// While locked, even the right password is refused, so a guesser cannot learn that a guess was correct.
/// </summary>
public static class SignInPolicy
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    public static bool IsLocked(User user, DateTimeOffset now) => user.LockedUntil is { } until && until > now;

    /// <summary>Applies the result of a password check to the account and returns what the caller is told.</summary>
    public static SignInDecision Apply(User user, bool passwordMatches, DateTimeOffset now)
    {
        if (IsLocked(user, now)) return SignInDecision.Locked;
        if (user.LockedUntil is not null)
        {
            // the lock has run out: start counting again
            user.LockedUntil = null;
            user.FailedSignIns = 0;
        }
        if (passwordMatches)
        {
            user.FailedSignIns = 0;
            user.LastSignInAt = now;
            return SignInDecision.Succeeded;
        }
        user.FailedSignIns++;
        if (user.FailedSignIns < MaxFailures) return SignInDecision.Failed;
        user.LockedUntil = now + LockDuration;
        return SignInDecision.Locked;
    }

    public static int AttemptsLeft(User user) => Math.Max(0, MaxFailures - user.FailedSignIns);

    /// <summary>"morgan.ellis@example.com" → "mo***@ex***.com": failed sign-ins are audited without the full address.</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "***";
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        var local = email[..at];
        var domain = email[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var host = dot > 0 ? domain[..dot] : domain;
        var tld = dot > 0 ? domain[dot..] : "";
        static string Keep(string s) => s.Length <= 2 ? s[..Math.Min(1, s.Length)] : s[..2];
        return $"{Keep(local)}***@{Keep(host)}***{tld}";
    }
}
