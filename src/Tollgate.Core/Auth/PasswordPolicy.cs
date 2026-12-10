namespace Tollgate.Core.Auth;

/// <summary>
/// Password rules of console accounts, after NIST SP 800-63B: length over composition rules, a maximum long enough for
/// passphrases, and refusal of passwords that are common or contain the address. No forced periodic change.
/// </summary>
public static class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 128;

    // passwords of 12 characters or more that appear near the top of public breach lists
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "123456789012", "1234567890123", "12345678901234", "123456123456", "password1234", "password12345", "password123456",
        "passwordpassword", "qwertyuiop12", "qwertyuiop123", "qwerty123456", "1q2w3e4r5t6y", "1qaz2wsx3edc", "zaq12wsxcde3",
        "iloveyou1234", "abcdefghijkl", "abc123456789", "aaaaaaaaaaaa", "111111111111", "000000000000", "welcome12345",
        "letmein12345", "administrator", "administrator1", "changeme1234", "tollgate1234", "tollgatetollgate",
    };

    /// <summary>The first rule the password breaks, in words the user can act on; null when it is acceptable.</summary>
    public static string? Problem(string? password, string email)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return $"Use at least {MinLength} characters.";
        if (password.Length > MaxLength) return $"Use at most {MaxLength} characters.";
        if (password.Distinct().Count() < 5) return "Use more different characters.";
        if (Common.Contains(password)) return "This password is too common. Choose another.";
        var local = email.Split('@')[0];
        if (local.Length >= 4 && password.Contains(local, StringComparison.OrdinalIgnoreCase)) return "Do not use your email address in the password.";
        return null;
    }
}
