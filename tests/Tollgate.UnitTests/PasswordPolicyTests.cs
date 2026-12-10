using Tollgate.Core.Auth;

namespace Tollgate.UnitTests;

public class PasswordPolicyTests
{
    [Theory]
    [InlineData("short1", "at least 12")]
    [InlineData("aaaaaaaaaaaaaaaa", "more different")]
    [InlineData("Password1234", "too common")]
    [InlineData("priya.raman-2026!", "email address")]
    public void Weak_passwords_are_refused_with_a_reason_the_user_can_act_on(string password, string expected)
    {
        Assert.Contains(expected, PasswordPolicy.Problem(password, "priya.raman@example.com"));
    }

    [Fact]
    public void Long_passphrases_pass_and_the_maximum_is_enforced()
    {
        Assert.Null(PasswordPolicy.Problem("correct horse battery staple", "priya@example.com"));
        Assert.Null(PasswordPolicy.Problem(new string('x', 120) + "abcdefgh", "priya@example.com"));
        Assert.Contains("at most", PasswordPolicy.Problem(new string('x', 125) + "abcdefgh", "priya@example.com"));
        Assert.Contains("at least", PasswordPolicy.Problem(null, "priya@example.com"));
    }
}
