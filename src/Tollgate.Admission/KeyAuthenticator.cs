using Tollgate.Core.Gateway;
using Tollgate.Core.Keys;

namespace Tollgate.Admission;

/// <summary>
/// The first stage of the proxy path (FR-KY-01). A missing, malformed, unknown, revoked or expired key gets the same answer,
/// so the response does not tell an attacker which keys exist.
/// </summary>
public sealed class KeyAuthenticator(PolicyCache cache, TimeProvider clock)
{
    public async ValueTask<KeyGrant?> AuthenticateAsync(string? authorizationHeader, CancellationToken ct)
    {
        var token = BearerToken(authorizationHeader);
        if (!VirtualKeySecret.IsWellFormed(token)) return null;
        var grant = await cache.FindKeyAsync(VirtualKeySecret.Hash(token!), ct);
        return grant is null || grant.IsExpiredAt(clock.GetUtcNow()) ? null : grant;
    }

    public static string? BearerToken(string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[7..].Trim();
        return token.Length == 0 ? null : token;
    }
}
