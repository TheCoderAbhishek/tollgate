using Tollgate.Core.Auth;
using Tollgate.Core.Model;

namespace Tollgate.UnitTests;

public class SignInPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private static User NewUser() => new() { Email = "a@example.com", DisplayName = "A", PasswordHash = "x" };

    [Fact]
    public void Five_failures_lock_the_account_for_15_minutes()
    {
        var u = NewUser();
        for (var i = 1; i <= 4; i++) Assert.Equal(SignInDecision.Failed, SignInPolicy.Apply(u, false, T0));
        Assert.Equal(1, SignInPolicy.AttemptsLeft(u));
        Assert.Equal(SignInDecision.Locked, SignInPolicy.Apply(u, false, T0));
        Assert.Equal(T0.AddMinutes(15), u.LockedUntil);
    }

    [Fact]
    public void While_locked_even_the_right_password_is_refused()
    {
        var u = NewUser();
        for (var i = 0; i < 5; i++) SignInPolicy.Apply(u, false, T0);
        Assert.Equal(SignInDecision.Locked, SignInPolicy.Apply(u, true, T0.AddMinutes(14)));
        Assert.Null(u.LastSignInAt);
    }

    [Fact]
    public void After_the_lock_the_count_starts_again()
    {
        var u = NewUser();
        for (var i = 0; i < 5; i++) SignInPolicy.Apply(u, false, T0);
        Assert.Equal(SignInDecision.Failed, SignInPolicy.Apply(u, false, T0.AddMinutes(15)));
        Assert.Null(u.LockedUntil);
        Assert.Equal(1, u.FailedSignIns);
        Assert.Equal(SignInDecision.Succeeded, SignInPolicy.Apply(u, true, T0.AddMinutes(16)));
        Assert.Equal(0, u.FailedSignIns);
        Assert.Equal(T0.AddMinutes(16), u.LastSignInAt);
    }

    [Fact]
    public void A_success_resets_the_failures()
    {
        var u = NewUser();
        SignInPolicy.Apply(u, false, T0);
        SignInPolicy.Apply(u, false, T0);
        Assert.Equal(SignInDecision.Succeeded, SignInPolicy.Apply(u, true, T0));
        Assert.Equal(SignInPolicy.MaxFailures, SignInPolicy.AttemptsLeft(u));
    }

    [Theory]
    [InlineData("lena.vogel@example.com", "le***@ex***.com")]
    [InlineData("a@b.io", "a***@b***.io")]
    [InlineData("not-an-address", "***")]
    [InlineData(null, "***")]
    public void Failed_sign_ins_are_audited_with_a_masked_address(string? email, string masked) => Assert.Equal(masked, SignInPolicy.MaskEmail(email));
}
