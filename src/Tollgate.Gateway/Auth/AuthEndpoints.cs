using System.Net.Mail;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tollgate.Core.Auth;
using Tollgate.Core.Model;
using Tollgate.Gateway.Admin;
using Tollgate.Gateway.Hosting;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Auth;

public sealed record LoginRequest(string? Email, string? Password);
public sealed record DemoLoginRequest(UserRole? Role);
public sealed record ConsoleUser(Guid Id, string Email, string Name, UserRole Role, bool Demo);
public sealed record LoginResponse(string AccessToken, string TokenType, DateTimeOffset ExpiresAt, ConsoleUser User);
public sealed record InspectRequest(TokenPurpose? Purpose, string? Token);
/// <summary>Either the token of the emailed link, or the email address with the emailed code.</summary>
public sealed record AcceptInvitationRequest(string? Token, string? Email, string? Code, string? Password, string? Name);
public sealed record ForgotPasswordRequest(string? Email);
public sealed record ResetPasswordRequest(string? Token, string? Email, string? Code, string? Password);

/// <summary>
/// Console sign-in and sessions (FR-AD-01, S-01, D-60). Unknown addresses, invited accounts and wrong passwords get the same
/// answer, every attempt is audited (FR-AD-03), and an account is locked for 15 minutes after 5 failures. A sign-in returns
/// a 15-minute access token and sets the refresh cookie; refresh rotates it; sign-out ends the session on the server.
/// </summary>
public static class AuthEndpoints
{
    public const string SignInLimiter = "sign-in";
    /// <summary>Invitation, reset and code endpoints: per client address, separate from sign-in.</summary>
    public const string AccountLimiter = "account";
    /// <summary>Refresh and sign-out: per client address, generous, since every tab refreshes.</summary>
    public const string SessionLimiter = "session";
    private const string Incorrect = "Email or password is incorrect.";
    private const string BadProof = "This link or code is not valid. It may have expired or been used already.";

    public static void MapAuth(this RouteGroupBuilder admin)
    {
        var auth = admin.MapGroup("/auth").WithTags("Authentication");

        auth.MapPost("/login", Login).AllowAnonymous().RequireRateLimiting(SignInLimiter)
            .WithSummary("Sign in with email and password; sets the refresh cookie")
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status423Locked).ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapGet("/demo", (IOptions<DemoOptions> demo) => Results.Ok(new { enabled = demo.Value.Enabled })).AllowAnonymous()
            .WithSummary("Whether the sign-in screen offers the demonstration role picker");

        auth.MapPost("/demo", DemoLogin).AllowAnonymous().RequireRateLimiting(SignInLimiter)
            .WithSummary("Sign in as the demonstration user of a role (demonstration environment only)");

        auth.MapPost("/refresh", Refresh).AllowAnonymous().RequireRateLimiting(SessionLimiter)
            .WithSummary("A new access token from the refresh cookie, which rotates (header X-Tollgate-Console required)")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        auth.MapPost("/logout", Logout).AllowAnonymous().RequireRateLimiting(SessionLimiter)
            .WithSummary("End the session of the refresh cookie and clear it (header X-Tollgate-Console required)");

        auth.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            id = user.UserId(), email = user.Email(), name = user.Identity?.Name, role = user.Role(),
        })).WithSummary("The signed-in user");

        auth.MapPost("/tokens/inspect", Inspect).AllowAnonymous().RequireRateLimiting(AccountLimiter)
            .WithSummary("Whom an emailed link is for, so the screen can greet them; does not spend it");

        auth.MapPost("/invitation/accept", AcceptInvitation).AllowAnonymous().RequireRateLimiting(AccountLimiter)
            .WithSummary("Prove the address with the emailed link or code, set a password, and sign in")
            .ProducesValidationProblem();

        auth.MapPost("/password/forgot", ForgotPassword).AllowAnonymous().RequireRateLimiting(AccountLimiter)
            .WithSummary("Email a reset link and code, if the address belongs to an active account (the answer is the same either way)");

        auth.MapPost("/password/reset", ResetPassword).AllowAnonymous().RequireRateLimiting(AccountLimiter)
            .WithSummary("Set a new password with the emailed link or code; every session of the account ends")
            .ProducesValidationProblem();
    }

    private static async Task<IResult> Login(LoginRequest body, HttpContext http, TollgateDbContext db, IPasswordHasher<User> hasher, TokenIssuer tokens,
        SessionStore sessions, AuditTrail audit, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrEmpty(body.Password))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["credentials"] = ["Email and password are required."] });

        var email = NormaliseEmail(body.Email);
        var now = clock.GetUtcNow();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == email, ct);
        if (user?.PasswordHash is null)
        {
            // hash anyway, so that an unknown or invited address takes as long as a wrong password
            hasher.VerifyHashedPassword(Dummy, DummyHash, body.Password);
            audit.Record(db, AuditActions.SignInFailed, actorLabel: SignInPolicy.MaskEmail(email), actorId: user?.Id, targetType: "console",
                after: new { reason = user is null ? "unknown_user" : "not_activated" });
            await db.SaveChangesAsync(ct);
            return Problem(StatusCodes.Status401Unauthorized, Incorrect);
        }

        var verdict = hasher.VerifyHashedPassword(user, user.PasswordHash, body.Password);
        var matches = verdict != PasswordVerificationResult.Failed;
        var decision = SignInPolicy.Apply(user, matches, now);
        if (decision == SignInDecision.Succeeded)
        {
            if (user.Status == UserStatus.Disabled)
            {
                // told only to someone who knows the password
                audit.Record(db, AuditActions.SignInFailed, actorLabel: SignInPolicy.MaskEmail(email), actorId: user.Id, actorRole: user.Role.ToString(),
                    targetType: "console", after: new { reason = "disabled" });
                await db.SaveChangesAsync(ct);
                return Problem(StatusCodes.Status403Forbidden, "This account is disabled. Ask a Tollgate administrator.");
            }
            if (verdict == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = hasher.HashPassword(user, body.Password);
            return await SignedIn(http, db, tokens, sessions, audit, user, "password", ct);
        }

        audit.Record(db, AuditActions.SignInFailed, actorLabel: SignInPolicy.MaskEmail(email), actorId: user.Id, actorRole: user.Role.ToString(), targetType: "console",
            after: new { reason = decision == SignInDecision.Locked ? "locked" : "wrong_password", failedAttempts = user.FailedSignIns });
        await db.SaveChangesAsync(ct);
        return decision == SignInDecision.Locked
            ? Results.Problem(statusCode: StatusCodes.Status423Locked, title: "Account locked",
                detail: $"Too many failed attempts. Try again after {user.LockedUntil:HH:mm} UTC.",
                extensions: new Dictionary<string, object?> { ["lockedUntil"] = user.LockedUntil })
            : Problem(StatusCodes.Status401Unauthorized, Incorrect);
    }

    private static async Task<IResult> DemoLogin(DemoLoginRequest body, HttpContext http, TollgateDbContext db, TokenIssuer tokens, SessionStore sessions,
        AuditTrail audit, IOptions<DemoOptions> demo, TimeProvider clock, CancellationToken ct)
    {
        if (!demo.Value.Enabled) return Results.NotFound();
        if (body.Role is not { } role)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Choose administrator, finance or security."] });
        var user = await db.Users.Where(u => u.IsDemo && u.Role == role && u.DisabledAt == null).OrderBy(u => u.CreatedAt).FirstOrDefaultAsync(ct);
        if (user is null) return Problem(StatusCodes.Status404NotFound, "No demonstration user exists for this role. Run the seed (migrate with Demo:Enabled).");
        user.LastSignInAt = clock.GetUtcNow();
        return await SignedIn(http, db, tokens, sessions, audit, user, "demo", ct);
    }

    private static async Task<IResult> Refresh(HttpContext http, TollgateDbContext db, TokenIssuer tokens, SessionStore sessions, AuditTrail audit, CancellationToken ct)
    {
        if (!FromConsole(http)) return ConsoleHeaderMissing();
        var result = await sessions.RefreshAsync(http.Request.Cookies[ConsoleSessionOptions.CookieName], ct);
        if (result.Outcome == RefreshOutcome.Reused)
        {
            audit.Record(db, AuditActions.SessionReuse, actorId: result.Session!.UserId, actorLabel: "system", targetType: "session", targetId: result.Session.Id,
                after: new { method = result.Session.Method });
            await db.SaveChangesAsync(ct);
        }
        if (result.Outcome != RefreshOutcome.Rotated)
        {
            SessionStore.ClearCookie(http.Response);
            return Problem(StatusCodes.Status401Unauthorized, "Your session has ended. Sign in again.");
        }
        SessionStore.SetCookie(http.Response, result.Token!, result.Session!.ExpiresAt);
        var (token, expires) = tokens.Issue(result.User!, result.Session.Id);
        return Results.Ok(new LoginResponse(token, "Bearer", expires, ToConsoleUser(result.User!)));
    }

    private static async Task<IResult> Logout(HttpContext http, TollgateDbContext db, SessionStore sessions, AuditTrail audit, CancellationToken ct)
    {
        if (!FromConsole(http)) return ConsoleHeaderMissing();
        SessionStore.ClearCookie(http.Response);
        var cookie = http.Request.Cookies[ConsoleSessionOptions.CookieName];
        if (SessionStore.SessionOf(cookie) is not { } id) return Results.NoContent();
        var hash = SessionStore.Hash(cookie!);
        // only the holder of the current (or just replaced) token may end the session
        var session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && (s.RefreshHash == hash || s.PreviousHash == hash) && s.RevokedAt == null, ct);
        if (session is null) return Results.NoContent();
        await sessions.RevokeAsync(session.Id, "sign_out", ct);
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == session.UserId, ct);
        audit.Record(db, AuditActions.SignOut, actorLabel: user.Email, actorId: user.Id, actorRole: user.Role.ToString(), targetType: "session", targetId: session.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Inspect(InspectRequest body, TollgateDbContext db, OneTimeTokens proofs, CancellationToken ct)
    {
        var row = await proofs.FindByLinkAsync(body.Purpose ?? TokenPurpose.Invitation, body.Token, ct);
        var user = row is null ? null : await db.Users.AsNoTracking().SingleAsync(u => u.Id == row.UserId, ct);
        if (user is null || !Usable(user, row!.Purpose)) return Problem(StatusCodes.Status400BadRequest, BadProof);
        return Results.Ok(new { email = user.Email, name = user.DisplayName, role = user.Role, expiresAt = row!.ExpiresAt });
    }

    private static async Task<IResult> AcceptInvitation(AcceptInvitationRequest body, HttpContext http, TollgateDbContext db, OneTimeTokens proofs,
        IPasswordHasher<User> hasher, TokenIssuer tokens, SessionStore sessions, AuditTrail audit, TimeProvider clock, CancellationToken ct)
    {
        var name = body.Name?.Trim();
        if (name is { Length: > 120 })
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Use at most 120 characters."] });
        var (user, row) = await FindProofAsync(db, proofs, TokenPurpose.Invitation, body.Token, body.Email, body.Code, ct);
        if (user is null || row is null) return Problem(StatusCodes.Status400BadRequest, BadProof);
        if (PasswordPolicy.Problem(body.Password, user.Email) is { } problem)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = [problem] });

        var now = clock.GetUtcNow();
        row.UsedAt = now;
        user.PasswordHash = hasher.HashPassword(user, body.Password!);
        user.EmailVerifiedAt = now;
        user.PasswordChangedAt = now;
        if (!string.IsNullOrEmpty(name)) user.DisplayName = name;
        user.LastSignInAt = now;
        audit.Record(db, AuditActions.UserActivated, actorLabel: user.Email, actorId: user.Id, actorRole: user.Role.ToString(), targetType: "user",
            targetId: user.Id, targetLabel: user.Email, after: new { proof = body.Token is null ? "code" : "link" });
        await proofs.SpendOthersAsync(row, ct);
        return await SignedIn(http, db, tokens, sessions, audit, user, "password", ct);
    }

    private static async Task<IResult> ForgotPassword(ForgotPasswordRequest body, TollgateDbContext db, AuditTrail audit, TimeProvider clock, CancellationToken ct)
    {
        var accepted = Results.Accepted(value: new { message = "If the address belongs to an active account, an email with a reset link and code is on its way." });
        if (string.IsNullOrWhiteSpace(body.Email)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter your email address."] });
        var email = NormaliseEmail(body.Email);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == email, ct);
        if (user is null || user.Status != UserStatus.Active || user.IsDemo) return accepted;
        var now = clock.GetUtcNow();
        // one email a minute per account, whatever the number of addresses asking
        if (await db.EmailOutbox.AnyAsync(m => m.UserId == user.Id && m.Kind == EmailKind.PasswordReset && m.CreatedAt > now.AddMinutes(-1), ct)) return accepted;
        db.EmailOutbox.Add(new EmailMessage { UserId = user.Id, Kind = EmailKind.PasswordReset, CreatedAt = now, NextAttemptAt = now });
        audit.Record(db, AuditActions.PasswordResetRequested, actorLabel: SignInPolicy.MaskEmail(email), actorId: user.Id, targetType: "user", targetId: user.Id);
        await db.SaveChangesAsync(ct);
        return accepted;
    }

    private static async Task<IResult> ResetPassword(ResetPasswordRequest body, TollgateDbContext db, OneTimeTokens proofs, IPasswordHasher<User> hasher,
        SessionStore sessions, AuditTrail audit, TimeProvider clock, CancellationToken ct)
    {
        var (user, row) = await FindProofAsync(db, proofs, TokenPurpose.PasswordReset, body.Token, body.Email, body.Code, ct);
        if (user is null || row is null) return Problem(StatusCodes.Status400BadRequest, BadProof);
        if (PasswordPolicy.Problem(body.Password, user.Email) is { } problem)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = [problem] });

        var now = clock.GetUtcNow();
        row.UsedAt = now;
        user.PasswordHash = hasher.HashPassword(user, body.Password!);
        user.PasswordChangedAt = now;
        user.FailedSignIns = 0;
        user.LockedUntil = null;
        db.EmailOutbox.Add(new EmailMessage { UserId = user.Id, Kind = EmailKind.PasswordChanged, CreatedAt = now, NextAttemptAt = now });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ended = await sessions.RevokeAllAsync(user.Id, "password_reset", ct);
        await proofs.SpendOthersAsync(row, ct);
        audit.Record(db, AuditActions.PasswordReset, actorLabel: user.Email, actorId: user.Id, actorRole: user.Role.ToString(), targetType: "user",
            targetId: user.Id, targetLabel: user.Email, after: new { proof = body.Token is null ? "code" : "link", sessionsEnded = ended });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    /// <summary>The account and unspent token proved by a link token, or by an address and code. Both null when neither proves anything.</summary>
    private static async Task<(User?, UserToken?)> FindProofAsync(TollgateDbContext db, OneTimeTokens proofs, TokenPurpose purpose, string? token,
        string? email, string? code, CancellationToken ct)
    {
        UserToken? row;
        User? user;
        if (!string.IsNullOrEmpty(token))
        {
            row = await proofs.FindByLinkAsync(purpose, token, ct);
            user = row is null ? null : await db.Users.SingleAsync(u => u.Id == row.UserId, ct);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code)) return (null, null);
            var normalised = NormaliseEmail(email);
            user = await db.Users.SingleOrDefaultAsync(u => u.Email == normalised, ct);
            row = user is null ? null : await proofs.FindByCodeAsync(purpose, user.Id, code, ct);
        }
        return user is null || row is null || !Usable(user, purpose) ? (null, null) : (user, row);
    }

    private static bool Usable(User user, TokenPurpose purpose) =>
        purpose == TokenPurpose.Invitation ? user.Status == UserStatus.Invited : user.Status == UserStatus.Active;

    private static async Task<IResult> SignedIn(HttpContext http, TollgateDbContext db, TokenIssuer tokens, SessionStore sessions, AuditTrail audit,
        User user, string method, CancellationToken ct)
    {
        var (session, refresh) = sessions.Start(user, method, http);
        audit.Record(db, AuditActions.SignIn, actorLabel: user.Email, actorId: user.Id, actorRole: user.Role.ToString(), targetType: "console", after: new { method });
        await db.SaveChangesAsync(ct);
        SessionStore.SetCookie(http.Response, refresh, session.ExpiresAt);
        var (token, expires) = tokens.Issue(user, session.Id);
        return Results.Ok(new LoginResponse(token, "Bearer", expires, ToConsoleUser(user)));
    }

    public static ConsoleUser ToConsoleUser(User user) => new(user.Id, user.Email, user.DisplayName, user.Role, user.IsDemo);

    public static string NormaliseEmail(string email) => email.Trim().ToLowerInvariant();

    public static bool IsValidEmail(string email) =>
        email.Length <= 254 && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && email.Contains('.', StringComparison.Ordinal);

    private static bool FromConsole(HttpContext http) => http.Request.Headers[ConsoleSessionOptions.ConsoleHeader] == "1";

    private static IResult ConsoleHeaderMissing() =>
        Problem(StatusCodes.Status403Forbidden, $"Send the header {ConsoleSessionOptions.ConsoleHeader}: 1 with requests that use the session cookie.");

    private static IResult Problem(int status, string detail) => Results.Problem(statusCode: status, detail: detail);

    private static readonly User Dummy = new() { Email = "nobody@invalid", DisplayName = "" };
    private static readonly string DummyHash = new PasswordHasher<User>().HashPassword(Dummy, Guid.NewGuid().ToString());
}
