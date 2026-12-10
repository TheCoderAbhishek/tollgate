using Azure.Security.KeyVault.Secrets;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Email;
using Tollgate.Gateway.Hosting;

// Account pieces without a database: options, templates, token formats, Key Vault names.
namespace Tollgate.IntegrationTests;

public class EmailOptionsTests
{
    private static EmailOptions Gmail(string? password = "abcd efgh ijkl mnop") => new EmailOptions
    {
        PublicUrl = "https://tollgate.example.com/",
        Smtp = new SmtpOptions { Host = "smtp.gmail.com", Username = "ops.tollgate@gmail.com", Password = password },
    }.Normalise();

    [Fact]
    public void Gmail_sends_as_the_login_and_accepts_the_app_password_as_google_shows_it()
    {
        var o = Gmail();
        Assert.Equal("ops.tollgate@gmail.com", o.FromAddress);
        Assert.Equal("abcdefghijklmnop", o.Smtp.Password);
        Assert.Equal("https://tollgate.example.com", o.PublicUrl);
        Assert.Empty(o.Problems(production: true));
    }

    [Fact]
    public void Missing_or_unsafe_settings_are_reported_at_start_up_not_at_the_first_email()
    {
        Assert.Contains(Gmail(password: null).Problems(true), p => p.Contains("user-secrets", StringComparison.Ordinal));
        var other = Gmail();
        other.FromAddress = "someone@else.example";
        Assert.Contains(other.Problems(true), p => p.Contains("Gmail address", StringComparison.Ordinal));

        var plain = new EmailOptions { PublicUrl = "http://tollgate.example.com", FromAddress = "a@b.example", Smtp = new() { Host = "relay", Security = SmtpSecurity.None } }.Normalise();
        Assert.Contains(plain.Problems(true), p => p.Contains("https", StringComparison.Ordinal));
        Assert.Contains(plain.Problems(true), p => p.Contains("clear text", StringComparison.Ordinal));
        Assert.Empty(plain.Problems(production: false));

        var pickup = new EmailOptions { Provider = EmailProvider.PickupDirectory, PublicUrl = "http://localhost:8090", FromAddress = "a@b.example" }.Normalise();
        Assert.Contains(pickup.Problems(false), p => p.Contains("PickupDirectory is required", StringComparison.Ordinal));
        pickup.PickupDirectory = "/mail";
        Assert.Empty(pickup.Problems(false));
        Assert.Contains(pickup.Problems(true), p => p.Contains("only in development", StringComparison.Ordinal));
    }

    [Fact]
    public void Retries_back_off_from_30_seconds_to_at_most_30_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), EmailDispatcher.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(60), EmailDispatcher.Backoff(2));
        Assert.Equal(TimeSpan.FromMinutes(30), EmailDispatcher.Backoff(20));
    }
}

public class EmailTemplateTests
{
    private static readonly EmailOptions Options = new() { FromAddress = "no-reply@tollgate.example", PublicUrl = "https://tollgate.example" };
    private static readonly User Invitee = new() { Email = "priya@example.com", DisplayName = "Priya <b>R</b>", Role = UserRole.Security };

    [Fact]
    public void An_invitation_puts_the_token_in_the_fragment_carries_the_code_and_escapes_names()
    {
        var m = EmailTemplates.Invitation(Options, Invitee, "Ananya & co", "tok_ABC-123", "042917", DateTimeOffset.Parse("2026-12-11T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("https://tollgate.example/activate#token=tok_ABC-123", m.TextBody);
        Assert.DoesNotContain("?token=", m.TextBody + m.HtmlBody);
        Assert.Contains("042917", m.TextBody);
        Assert.Contains("042917", m.HtmlBody);
        Assert.Contains("as security", m.TextBody);
        Assert.Contains("11 December 2026 at 10:00 UTC", m.TextBody);
        Assert.Contains("Priya &lt;b&gt;R&lt;/b&gt;", m.HtmlBody);
        Assert.Contains("Ananya &amp; co", m.HtmlBody);
        Assert.Equal("auto-generated", m.Headers["Auto-Submitted"]);
        Assert.Equal("priya@example.com", m.To.Mailboxes.Single().Address);
    }

    [Fact]
    public void The_change_notice_carries_no_link()
    {
        var m = EmailTemplates.PasswordChanged(Options, Invitee, DateTimeOffset.UtcNow);
        Assert.DoesNotContain("token", m.TextBody + m.HtmlBody, StringComparison.OrdinalIgnoreCase);
    }
}

public class SessionTokenTests
{
    [Fact]
    public void A_refresh_token_names_its_session_and_anything_else_names_none()
    {
        var id = Guid.CreateVersion7();
        var token = SessionStore.NewRefreshToken(id);
        Assert.Equal(id, SessionStore.SessionOf(token));
        Assert.True(token.Length > 70);
        Assert.Null(SessionStore.SessionOf(null));
        Assert.Null(SessionStore.SessionOf(SessionStore.NewToken()));
        Assert.Null(SessionStore.SessionOf("not-a-guid-at-all-not-a-guid-at-a.secret"));
        Assert.Null(SessionStore.SessionOf(token + new string('x', 100)));
        Assert.NotEqual(SessionStore.Hash(token), SessionStore.Hash(SessionStore.NewRefreshToken(id)));
    }

    [Fact]
    public void Derived_keys_differ_by_purpose_and_are_stable()
    {
        var keys = new Keyring(new byte[32]);
        Assert.Equal(keys.Derive("email-code"), keys.Derive("email-code"));
        Assert.NotEqual(keys.Derive("email-code"), keys.Derive("other"));
    }
}

public class KeyVaultSecretNameTests
{
    [Theory]
    [InlineData("gateway", "gateway--Email--Smtp--Password", true, "Email:Smtp:Password")]
    [InlineData("gateway", "gateway--ConnectionStrings--Default", true, "ConnectionStrings:Default")]
    [InlineData("gateway", "jobs--ConnectionStrings--Default", false, null)]
    [InlineData("jobs", "jobs--ConnectionStrings--Default", true, "ConnectionStrings:Default")]
    [InlineData("jobs", "gateway--Jwt--SigningKey", false, null)]
    public void Each_process_loads_only_its_own_secrets(string prefix, string name, bool loads, string? key)
    {
        var manager = new PrefixedSecretManager(prefix);
        Assert.Equal(loads, manager.Load(new SecretProperties(name)));
        if (loads) Assert.Equal(key, manager.GetKey(new KeyVaultSecret(name, "value")));
    }
}
