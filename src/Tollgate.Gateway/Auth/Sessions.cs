using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Tollgate.Core.Model;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Auth;

/// <summary>
/// Console sessions (D-60). A sign-in gives a 15-minute access token, held only in the page's memory, and a refresh token
/// in an HttpOnly, Secure, SameSite=Strict cookie that scripts cannot read. The refresh token rotates on every use.
/// </summary>
public sealed class ConsoleSessionOptions
{
    public const string Section = "Session";
    public const string CookieName = "tollgate_refresh";
    /// <summary>The cookie is sent only to the session endpoints, never with other API calls.</summary>
    public const string CookiePath = "/admin/v1/auth";
    /// <summary>
    /// Required on the endpoints that read the cookie. A cross-site form cannot set a header, and a cross-site script cannot
    /// send one without a CORS preflight the gateway never grants: a second guard against CSRF next to SameSite.
    /// </summary>
    public const string ConsoleHeader = "X-Tollgate-Console";

    /// <summary>A session that is not used (no refresh) for this long ends.</summary>
    public int IdleMinutes { get; set; } = 120;
    /// <summary>A session ends this long after sign-in, however active.</summary>
    public int AbsoluteHours { get; set; } = 12;
    /// <summary>How long the refresh token just replaced is still accepted, for two tabs that refresh at the same moment.</summary>
    public int RefreshGraceSeconds { get; set; } = 30;
    /// <summary>How long a gateway trusts its last answer to "is this session still open?" before asking the database again.</summary>
    public int CheckCacheSeconds { get; set; } = 15;
}

public enum RefreshOutcome { Rotated, Invalid, Reused }

public sealed record RefreshResult(RefreshOutcome Outcome, User? User = null, UserSession? Session = null, string? Token = null);

/// <summary>Starts, rotates and ends console sessions. Only SHA-256 hashes of refresh tokens are stored.</summary>
public sealed class SessionStore(TollgateDbContext db, IOptions<ConsoleSessionOptions> options, TimeProvider clock, IMemoryCache cache)
{
    private readonly ConsoleSessionOptions _o = options.Value;

    public static string NewToken() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// A refresh token is "{session id}.{256 random bits}": the id lets a replayed token of any age be traced to its session,
    /// which is then ended; only the hash of the whole token is stored.
    /// </summary>
    public static string NewRefreshToken(Guid sessionId) => $"{sessionId:N}.{NewToken()}";

    public static Guid? SessionOf(string? token) =>
        token is { Length: > 33 and <= 100 } && token[32] == '.' && Guid.TryParseExact(token[..32], "N", out var id) ? id : null;

    /// <summary>Adds a session for the user to the context; the caller saves. Returns the refresh token, which is shown once.</summary>
    public (UserSession Session, string Token) Start(User user, string method, HttpContext http)
    {
        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7();
        var token = NewRefreshToken(id);
        var session = new UserSession
        {
            Id = id, UserId = user.Id, RefreshHash = Hash(token), Method = method, CreatedAt = now, LastUsedAt = now,
            ExpiresAt = now.AddHours(_o.AbsoluteHours),
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Truncate(http.Request.Headers.UserAgent.ToString(), 300),
        };
        db.UserSessions.Add(session);
        return (session, token);
    }

    public async Task<RefreshResult> RefreshAsync(string? token, CancellationToken ct)
    {
        if (SessionOf(token) is not { } sessionId) return new(RefreshOutcome.Invalid);
        var hash = Hash(token!);
        var now = clock.GetUtcNow();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);
            if (session is null || session.RevokedAt is not null) return new(RefreshOutcome.Invalid);
            if (now >= session.ExpiresAt || now - session.LastUsedAt > TimeSpan.FromMinutes(_o.IdleMinutes)) return new(RefreshOutcome.Invalid);

            if (session.RefreshHash != hash)
            {
                var recent = session.RotatedAt is { } rotated && now - rotated <= TimeSpan.FromSeconds(_o.RefreshGraceSeconds);
                // the token just replaced, a moment after rotation: another tab refreshed first, which is fine
                if (!(recent && session.PreviousHash == hash))
                {
                    // any other earlier token of this session means someone kept a copy: end the session
                    await RevokeAsync(session.Id, "reuse", ct);
                    return new(RefreshOutcome.Reused, Session: session);
                }
            }

            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == session.UserId, ct);
            if (user is null || user.Status != UserStatus.Active)
            {
                await RevokeAsync(session.Id, "account", ct);
                return new(RefreshOutcome.Invalid);
            }

            var next = NewRefreshToken(session.Id);
            var current = session.RefreshHash;
            // conditional on the hash read above: of two concurrent refreshes only one rotates, the other goes round again
            var changed = await db.UserSessions.Where(s => s.Id == session.Id && s.RefreshHash == current && s.RevokedAt == null)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.PreviousHash, current)
                    .SetProperty(s => s.RefreshHash, Hash(next))
                    .SetProperty(s => s.RotatedAt, now)
                    .SetProperty(s => s.LastUsedAt, now), ct);
            if (changed == 1) return new(RefreshOutcome.Rotated, user, session, next);
        }
        return new(RefreshOutcome.Invalid);
    }

    public async Task RevokeAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.UserSessions.Where(s => s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now).SetProperty(s => s.RevokedReason, reason), ct);
        cache.Remove(CacheKey(sessionId));
    }

    /// <summary>Ends every open session of the account (password reset, role change, disabled). Returns how many.</summary>
    public async Task<int> RevokeAllAsync(Guid userId, string reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ids = await db.UserSessions.Where(s => s.UserId == userId && s.RevokedAt == null).Select(s => s.Id).ToListAsync(ct);
        if (ids.Count == 0) return 0;
        await db.UserSessions.Where(s => ids.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now).SetProperty(s => s.RevokedReason, reason), ct);
        foreach (var id in ids) cache.Remove(CacheKey(id));
        return ids.Count;
    }

    /// <summary>
    /// Whether an access token's session is still open. Asked on every authenticated request; the answer is cached for a few
    /// seconds, and dropped at once when this gateway ends the session. Another instance learns of it within the cache time.
    /// </summary>
    public async Task<bool> IsOpenAsync(Guid sessionId, CancellationToken ct)
    {
        if (cache.TryGetValue(CacheKey(sessionId), out bool open)) return open;
        var now = clock.GetUtcNow();
        open = await db.UserSessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.RevokedAt == null && s.ExpiresAt > now, ct);
        cache.Set(CacheKey(sessionId), open, TimeSpan.FromSeconds(_o.CheckCacheSeconds));
        return open;
    }

    public static void SetCookie(HttpResponse response, string token, DateTimeOffset expires) =>
        response.Cookies.Append(ConsoleSessionOptions.CookieName, token, CookieOptions(expires));

    public static void ClearCookie(HttpResponse response) =>
        response.Cookies.Delete(ConsoleSessionOptions.CookieName, CookieOptions(null));

    private static CookieOptions CookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true, // browsers treat http://localhost as secure, so this holds in local development too
        SameSite = SameSiteMode.Strict,
        Path = ConsoleSessionOptions.CookiePath,
        Expires = expires,
        IsEssential = true,
    };

    private static string CacheKey(Guid id) => "session:" + id.ToString("N");

    private static string? Truncate(string? s, int max) => string.IsNullOrEmpty(s) ? null : s.Length <= max ? s : s[..max];

    public static string Base64UrlEncode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Keys for purposes other than signing, derived (HKDF-SHA256) from the signing key, so there is no second secret to manage
/// and no key serves two purposes.
/// </summary>
public sealed class Keyring(byte[] master)
{
    public byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, info: Encoding.UTF8.GetBytes("tollgate:" + purpose));
}

public sealed record IssuedToken(UserToken Row, string Token, string Code);

public enum TokenCheck { Valid, Invalid }

/// <summary>
/// Single-use proofs sent by email: a link carrying 256 random bits and a six-digit code, either of which works once.
/// Issuing one spends every earlier unused one of the same purpose. Five wrong codes spend it too.
/// </summary>
public sealed class OneTimeTokens(TollgateDbContext db, Keyring keys, TimeProvider clock)
{
    public const int MaxCodeAttempts = 5;
    private readonly byte[] _codeKey = keys.Derive("email-code");

    public static TimeSpan Lifetime(TokenPurpose purpose) => purpose == TokenPurpose.Invitation ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(30);

    /// <summary>
    /// Adds the token to the context; the caller saves it in the same transaction as the email it goes in, and then calls
    /// <see cref="SpendOthersAsync"/>, so earlier links stop working only once the new one was delivered.
    /// </summary>
    public IssuedToken Issue(Guid userId, TokenPurpose purpose)
    {
        var now = clock.GetUtcNow();
        var token = SessionStore.NewToken();
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var row = new UserToken
        {
            UserId = userId, Purpose = purpose, TokenHash = SessionStore.Hash(token), CodeHash = "", CreatedAt = now, ExpiresAt = now + Lifetime(purpose),
        };
        row.CodeHash = CodeHash(row.Id, code);
        db.UserTokens.Add(row);
        return new IssuedToken(row, token, code);
    }

    /// <summary>Deletes every other unspent token of the same account and purpose.</summary>
    public Task<int> SpendOthersAsync(UserToken keep, CancellationToken ct) =>
        db.UserTokens.Where(t => t.UserId == keep.UserId && t.Purpose == keep.Purpose && t.UsedAt == null && t.Id != keep.Id).ExecuteDeleteAsync(ct);

    /// <summary>The unspent token behind a link, tracked, or null.</summary>
    public async Task<UserToken?> FindByLinkAsync(TokenPurpose purpose, string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        var hash = SessionStore.Hash(token);
        var now = clock.GetUtcNow();
        return await db.UserTokens.SingleOrDefaultAsync(t => t.TokenHash == hash && t.Purpose == purpose && t.UsedAt == null && t.ExpiresAt > now, ct);
    }

    /// <summary>
    /// The unspent token of the account whose code was typed, tracked, or null. A wrong code counts against the token and is
    /// saved at once, so that guesses are limited even when the caller then fails.
    /// </summary>
    public async Task<UserToken?> FindByCodeAsync(TokenPurpose purpose, Guid userId, string? code, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = await db.UserTokens.Where(t => t.UserId == userId && t.Purpose == purpose && t.UsedAt == null && t.ExpiresAt > now)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);
        if (row is null || row.Attempts >= MaxCodeAttempts) return null;
        var typed = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        if (typed.Length == 6 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CodeHash(row.Id, typed)), Encoding.ASCII.GetBytes(row.CodeHash)))
            return row;
        row.Attempts++;
        await db.SaveChangesAsync(ct);
        return null;
    }

    private string CodeHash(Guid tokenId, string code) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_codeKey, Encoding.UTF8.GetBytes($"{tokenId:N}:{code}")));
}
