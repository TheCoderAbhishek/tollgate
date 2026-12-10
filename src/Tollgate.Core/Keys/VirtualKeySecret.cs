using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Tollgate.Core.Keys;

/// <summary>A newly issued key. <see cref="Secret"/> exists only in the response that creates or rotates the key.</summary>
public sealed record IssuedKey(string Secret, string Prefix, string Hash);

/// <summary>
/// Virtual keys (PRD section 15): 32 random bytes, written in base 62 after the prefix "tg_". 62^43 exceeds 2^256, so the
/// encoded part is always 43 characters. Only the SHA-256 hash (lower-case hex) and the first 12 characters are stored.
/// </summary>
public static class VirtualKeySecret
{
    public const string Marker = "tg_";
    public const int RandomBytes = 32;
    public const int EncodedLength = 43;
    public const int Length = 3 + EncodedLength;
    public const int PrefixLength = 12;
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static IssuedKey Issue()
    {
        Span<byte> bytes = stackalloc byte[RandomBytes];
        RandomNumberGenerator.Fill(bytes);
        var secret = Marker + Base62(bytes);
        return new IssuedKey(secret, secret[..PrefixLength], Hash(secret));
    }

    /// <summary>
    /// A secret derived from key material and a label (HMAC-SHA256), for keys the gateway issues to itself and must find
    /// again after a restart: the demonstration traffic generator. Same shape as an issued secret.
    /// </summary>
    public static IssuedKey Derive(ReadOnlySpan<byte> material, string label)
    {
        Span<byte> bytes = stackalloc byte[RandomBytes];
        HMACSHA256.HashData(material, Encoding.UTF8.GetBytes(label), bytes);
        var secret = Marker + Base62(bytes);
        return new IssuedKey(secret, secret[..PrefixLength], Hash(secret));
    }

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Cheap shape check before any lookup: a malformed bearer token never reaches the key cache.</summary>
    public static bool IsWellFormed(string? candidate) =>
        candidate is { Length: Length } && candidate.StartsWith(Marker, StringComparison.Ordinal) && candidate.AsSpan(3).IndexOfAnyExcept(Alphabet) < 0;

    /// <summary>Constant-time comparison of two hex hashes, so that response time does not reveal how much of a hash matched.</summary>
    public static bool HashesEqual(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    private static string Base62(ReadOnlySpan<byte> bytes)
    {
        var value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        Span<char> chars = stackalloc char[EncodedLength];
        for (var i = EncodedLength - 1; i >= 0; i--)
        {
            value = BigInteger.DivRem(value, 62, out var rem);
            chars[i] = Alphabet[(int)rem];
        }
        return new string(chars);
    }
}
