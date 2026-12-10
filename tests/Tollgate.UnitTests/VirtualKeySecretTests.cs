using System.Security.Cryptography;
using System.Text;
using Tollgate.Core.Keys;
using Tollgate.Core.Model;

namespace Tollgate.UnitTests;

public class VirtualKeySecretTests
{
    [Fact]
    public void A_key_is_tg_and_43_base62_characters_with_a_12_character_prefix_and_its_sha256()
    {
        var k = VirtualKeySecret.Issue();
        Assert.StartsWith("tg_", k.Secret);
        Assert.Equal(46, k.Secret.Length);
        Assert.Matches("^tg_[0-9A-Za-z]{43}$", k.Secret);
        Assert.Equal(k.Secret[..12], k.Prefix);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(k.Secret))), k.Hash);
        Assert.Matches("^[0-9a-f]{64}$", k.Hash);
        Assert.True(VirtualKeySecret.IsWellFormed(k.Secret));
    }

    [Fact]
    public void Keys_do_not_repeat()
    {
        var secrets = Enumerable.Range(0, 2000).Select(_ => VirtualKeySecret.Issue().Secret).ToHashSet();
        Assert.Equal(2000, secrets.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sk-proj-abc")]
    [InlineData("tg_short")]
    [InlineData("tg_0123456789012345678901234567890123456789-12")]
    [InlineData("TG_0123456789012345678901234567890123456789012")]
    public void Malformed_tokens_are_rejected_before_any_lookup(string? candidate) => Assert.False(VirtualKeySecret.IsWellFormed(candidate));

    [Fact]
    public void Hash_comparison_is_exact()
    {
        var a = VirtualKeySecret.Issue().Hash;
        Assert.True(VirtualKeySecret.HashesEqual(a, a));
        Assert.False(VirtualKeySecret.HashesEqual(a, a[..63] + (a[63] == '0' ? '1' : '0')));
        Assert.False(VirtualKeySecret.HashesEqual(a, VirtualKeySecret.Issue().Hash));
    }

    [Fact]
    public void Status_follows_revocation_then_expiry()
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var key = new VirtualKey { Name = "prod", KeyHash = new string('0', 64), KeyPrefix = "tg_000000000" };
        Assert.Equal(KeyStatus.Active, key.StatusAt(now));
        key.ExpiresAt = now;
        Assert.Equal(KeyStatus.Expired, key.StatusAt(now));
        key.RevokedAt = now.AddDays(-1);
        Assert.Equal(KeyStatus.Revoked, key.StatusAt(now));
    }
}
