using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tollgate.Core.Model;
using Tollgate.Gateway.Hosting;

namespace Tollgate.Gateway.Auth;

/// <summary>Capabilities of the authorisation table of PRD section 15, one policy each. Endpoints name a capability, never a role.</summary>
public static class Capabilities
{
    /// <summary>Overview, usage, request log, and the names of teams and applications.</summary>
    public const string View = "view";
    public const string ManageApplications = "manage-applications";
    /// <summary>The keys of an application (prefixes and dates only): the keys and budgets screen of administrators and finance.</summary>
    public const string ViewKeys = "view-keys";
    public const string ManageBudgets = "manage-budgets";
    public const string ManageLimits = "manage-limits";
    public const string ManageGuardrails = "manage-guardrails";
    public const string ViewAudit = "view-audit";
    public const string ManageRoutes = "manage-routes";
    /// <summary>Invite console users, change their role, disable them (D-60).</summary>
    public const string ManageUsers = "manage-users";

    public static void Register(AuthorizationOptions o)
    {
        void Add(string name, params string[] roles) => o.AddPolicy(name, p => p.RequireAuthenticatedUser().RequireRole(roles));
        Add(View, Roles.Administrator, Roles.Finance, Roles.Security);
        Add(ManageApplications, Roles.Administrator);
        Add(ViewKeys, Roles.Administrator, Roles.Finance);
        Add(ManageBudgets, Roles.Administrator, Roles.Finance);
        Add(ManageLimits, Roles.Administrator);
        Add(ManageGuardrails, Roles.Administrator, Roles.Security);
        Add(ViewAudit, Roles.Administrator, Roles.Security);
        Add(ManageRoutes, Roles.Administrator);
        Add(ManageUsers, Roles.Administrator);
        // nothing is reachable without a decision: endpoints must name a capability or opt out explicitly
        o.FallbackPolicy = o.GetPolicy(View);
    }
}

/// <summary>
/// Signs console access tokens: HMAC-SHA256 JWTs valid for 15 minutes (D-60), each naming its session (sid), which is checked
/// on every request so that signing out, a password reset or a role change ends access at once rather than at expiry.
/// </summary>
public sealed class TokenIssuer(SymmetricSecurityKey key, JwtOptions options, TimeProvider clock)
{
    public const string RoleClaim = "role";
    public const string NameClaim = "name";
    public const string SessionClaim = "sid";

    public (string Token, DateTimeOffset ExpiresAt) Issue(User user, Guid sessionId)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(options.LifetimeMinutes);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = JwtOptions.Issuer,
            Audience = JwtOptions.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
                [JwtRegisteredClaimNames.Email] = user.Email,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                [NameClaim] = user.DisplayName,
                [RoleClaim] = user.Role.ToString(),
                [SessionClaim] = sessionId.ToString(),
            },
        });
        return (token, expires);
    }

    /// <summary>
    /// The signing key. Outside Development and the demonstration a configured key of at least 32 bytes is required.
    /// Otherwise a random key is made for this process, so no key is ever written into a file; tokens then end with a restart.
    /// </summary>
    public static SymmetricSecurityKey ResolveKey(JwtOptions options, bool allowEphemeral, ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(options.SigningKey))
        {
            var bytes = Encoding.UTF8.GetBytes(options.SigningKey);
            if (bytes.Length < 32) throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes (256 bits).");
            return new SymmetricSecurityKey(bytes);
        }
        if (!allowEphemeral)
            throw new InvalidOperationException("Jwt:SigningKey is not set. Set it from the secret store (environment variable Jwt__SigningKey).");
        logger.LogWarning("Jwt:SigningKey is not set: using a random key for this process. Console sessions end when the gateway restarts.");
        return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
    }

    public static void ConfigureBearer(JwtBearerOptions o, SymmetricSecurityKey key)
    {
        o.MapInboundClaims = false;
        // the proxy API authenticates virtual keys itself; do not try to read them as console tokens
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = c =>
            {
                if (c.Request.Path.StartsWithSegments("/v1")) c.NoResult();
                return Task.CompletedTask;
            },
            OnTokenValidated = async c =>
            {
                // a token outlives its session by at most the cache time of the session check
                var sid = c.Principal?.FindFirstValue(SessionClaim);
                var sessions = c.HttpContext.RequestServices.GetRequiredService<SessionStore>();
                if (!Guid.TryParse(sid, out var id) || !await sessions.IsOpenAsync(id, c.HttpContext.RequestAborted))
                    c.Fail("The session of this token has ended.");
            },
        };
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = JwtOptions.Issuer,
            ValidAudience = JwtOptions.Audience,
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            RoleClaimType = RoleClaim,
            NameClaimType = NameClaim,
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    }
}

public static class ClaimsPrincipalExtensions
{
    public static Guid? UserId(this ClaimsPrincipal p) => Guid.TryParse(p.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id) ? id : null;
    public static string? Email(this ClaimsPrincipal p) => p.FindFirstValue(JwtRegisteredClaimNames.Email);
    public static string? Role(this ClaimsPrincipal p) => p.FindFirstValue(TokenIssuer.RoleClaim);
    public static Guid? SessionId(this ClaimsPrincipal p) => Guid.TryParse(p.FindFirstValue(TokenIssuer.SessionClaim), out var id) ? id : null;
}
