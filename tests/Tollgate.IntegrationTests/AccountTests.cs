using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Model;

namespace Tollgate.IntegrationTests;

/// <summary>
/// Invite-only accounts, email proof by link or code, refresh-token sessions, sign-out, password reset and user management
/// (D-60, D-61), against the real SMTP client and PostgreSQL.
/// </summary>
[Collection(GatewayCollection.Name)]
public class AccountTests(GatewayFixture fx)
{
    private const string StrongPassword = "correct horse battery 42";
    private static async Task<JsonNode> Json(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
    private static string NewEmail() => $"invitee-{Guid.NewGuid():N}@test.example";

    /// <summary>The refresh cookie set by a response, with its attributes.</summary>
    private static (string Value, string Header) RefreshCookie(HttpResponseMessage r)
    {
        var header = r.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith("tollgate_refresh=", StringComparison.Ordinal));
        return (header.Split(';')[0]["tollgate_refresh=".Length..], header);
    }

    private HttpRequestMessage SessionRequest(string path, string? cookie, bool header = true)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, path);
        if (cookie is not null) m.Headers.Add("Cookie", $"tollgate_refresh={cookie}");
        if (header) m.Headers.Add("X-Tollgate-Console", "1");
        return m;
    }

    private static HttpClient WithBearer(HttpClient c, string token)
    {
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<(Guid Id, string Email)> InviteAsync(UserRole role = UserRole.Finance)
    {
        var admin = await fx.As(UserRole.Administrator);
        var email = NewEmail();
        var r = await admin.PostAsJsonAsync("/admin/v1/users", new { email = email.ToUpperInvariant(), name = "Priya Raman", role = role.ToString().ToLowerInvariant() });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var body = await Json(r);
        Assert.Equal(email, (string?)body["email"]);
        Assert.Equal("invited", (string?)body["status"]);
        return (Guid.Parse((string)body["id"]!), email);
    }

    private async Task<string> ActivateAsync(string email)
    {
        var mail = await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync);
        var r = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token = TestSmtpServer.Token(mail), password = StrongPassword });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (string)(await Json(r))["accessToken"]!;
    }

    [Fact]
    public async Task An_invitee_proves_the_address_with_the_emailed_link_sets_a_password_and_is_signed_in()
    {
        var (id, email) = await InviteAsync();

        // not usable before acceptance, with the same answer as a wrong password
        var early = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, early.StatusCode);
        Assert.Equal("Email or password is incorrect.", (string?)(await Json(early))["detail"]);

        var mail = await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync);
        Assert.Equal("no-reply@tollgate.test", mail.From.Mailboxes.Single().Address);
        Assert.Contains("https://console.tollgate.test/activate#token=", mail.TextBody);
        Assert.Contains("as finance", mail.TextBody);
        Assert.Contains($"relay-user\0{fx.SmtpPassword}", fx.Smtp.LastAuth); // the password from configuration reached the relay
        var token = TestSmtpServer.Token(mail);

        // only hashes are stored
        await using (var db = fx.OwnerDb())
        {
            var row = await db.UserTokens.SingleAsync(t => t.UserId == id);
            Assert.NotEqual(token, row.TokenHash);
            Assert.DoesNotContain(TestSmtpServer.Code(mail), row.CodeHash);
            Assert.InRange(row.ExpiresAt - row.CreatedAt, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));
        }

        var inspect = await Json(await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/tokens/inspect", new { purpose = "invitation", token }));
        Assert.Equal(email, (string?)inspect["email"]);

        var weak = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token, password = "password1234" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Contains("too common", (await Json(weak))["errors"]!["password"]![0]!.ToString());

        var accept = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token, password = StrongPassword, name = "Priya R." });
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        var (_, cookie) = RefreshCookie(accept);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/admin/v1/auth", cookie, StringComparison.OrdinalIgnoreCase);
        var body = await Json(accept);
        var expires = DateTimeOffset.Parse((string)body["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));

        var me = await Json(await WithBearer(fx.Anonymous(), (string)body["accessToken"]!).GetAsync("/admin/v1/auth/me"));
        Assert.Equal(email, (string?)me["email"]);
        Assert.Equal("Priya R.", (string?)me["name"]);

        // the link works once
        var again = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token, password = StrongPassword });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword })).StatusCode);

        await using var check = fx.OwnerDb();
        Assert.True(await check.AuditEvents.AnyAsync(e => e.Action == AuditActions.UserActivated && e.TargetId == id));
    }

    [Fact]
    public async Task The_emailed_code_works_instead_of_the_link_and_five_wrong_codes_spend_it()
    {
        var (_, email) = await InviteAsync();
        var mail = await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync);
        var code = TestSmtpServer.Code(mail);
        var wrong = code == "000000" ? "111111" : "000000";

        var bad = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { email, code = wrong, password = StrongPassword });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var ok = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { email = " " + email.ToUpperInvariant(), code = code[..3] + " " + code[3..], password = StrongPassword });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var (_, other) = await InviteAsync();
        var otherMail = await fx.Smtp.WaitForAsync(other, "invitation", fx.SendEmailAsync);
        var otherCode = TestSmtpServer.Code(otherMail);
        var guess = otherCode == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { email = other, code = guess, password = StrongPassword })).StatusCode);
        var late = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { email = other, code = otherCode, password = StrongPassword });
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
    }

    [Fact]
    public async Task An_expired_invitation_is_refused_and_a_resent_one_replaces_it()
    {
        var (id, email) = await InviteAsync();
        var first = TestSmtpServer.Token(await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync));
        await using (var db = fx.OwnerDb())
            await db.UserTokens.Where(t => t.UserId == id).ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.BadRequest, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token = first, password = StrongPassword })).StatusCode);

        var admin = await fx.As(UserRole.Administrator);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/admin/v1/users/{id}/invitation", null)).StatusCode);
        await fx.SendEmailAsync();
        var mails = fx.Smtp.Messages.Where(m => m.To.Mailboxes.Any(a => a.Address == email)).ToList();
        Assert.Equal(2, mails.Count);
        var second = TestSmtpServer.Token(mails[^1]);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.OK, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/invitation/accept", new { token = second, password = StrongPassword })).StatusCode);
    }

    [Fact]
    public async Task A_failed_delivery_keeps_no_token_and_is_retried()
    {
        var admin = await fx.As(UserRole.Administrator);
        await fx.SendEmailAsync(); // nothing of other tests left due
        fx.Smtp.FailNext = 1;
        var email = NewEmail();
        var created = await Json(await admin.PostAsJsonAsync("/admin/v1/users", new { email, name = "Retry Test", role = "security" }));
        var id = Guid.Parse((string)created["id"]!);
        await fx.SendEmailAsync();

        await using (var db = fx.OwnerDb())
        {
            var message = await db.EmailOutbox.SingleAsync(m => m.UserId == id);
            Assert.Equal(EmailStatus.Pending, message.Status);
            Assert.Equal(1, message.Attempts);
            Assert.Contains("451", message.LastError);
            Assert.False(await db.UserTokens.AnyAsync(t => t.UserId == id));
            await db.EmailOutbox.Where(m => m.Id == message.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        }
        await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync);
        await using var after = fx.OwnerDb();
        Assert.Equal(EmailStatus.Sent, (await after.EmailOutbox.SingleAsync(m => m.UserId == id)).Status);
        Assert.Equal(1, await after.UserTokens.CountAsync(t => t.UserId == id));
    }

    [Fact]
    public async Task Refresh_rotates_the_cookie_tolerates_a_second_tab_and_ends_the_session_when_an_old_token_is_replayed()
    {
        var email = await fx.CreateUserAsync(UserRole.Security, StrongPassword);
        var login = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword });
        var (first, _) = RefreshCookie(login);

        Assert.Equal(HttpStatusCode.Forbidden, (await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/refresh", first, header: false))).StatusCode);

        var r1 = await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/refresh", first));
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var (second, _) = RefreshCookie(r1);
        Assert.NotEqual(first, second);
        Assert.NotNull((string?)(await Json(r1))["accessToken"]);

        // another tab still holding the first token, within the grace window
        Assert.Equal(HttpStatusCode.OK, (await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/refresh", first))).StatusCode);

        // later, a replay of an old token is a stolen copy: the whole session ends
        await using (var db = fx.OwnerDb())
            await db.UserSessions.Where(s => s.PreviousHash != null && db.Users.Any(u => u.Id == s.UserId && u.Email == email))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.RotatedAt, DateTimeOffset.UtcNow.AddMinutes(-5)));
        var replay = await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/refresh", first));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        await using var check = fx.OwnerDb();
        var session = await check.UserSessions.SingleAsync(s => check.Users.Any(u => u.Id == s.UserId && u.Email == email));
        Assert.Equal("reuse", session.RevokedReason);
        Assert.True(await check.AuditEvents.AnyAsync(e => e.Action == AuditActions.SessionReuse && e.TargetId == session.Id));
    }

    [Fact]
    public async Task Sign_out_ends_the_session_on_the_server_so_neither_token_works_afterwards()
    {
        var email = await fx.CreateUserAsync(UserRole.Finance, StrongPassword);
        var login = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword });
        var access = (string)(await Json(login))["accessToken"]!;
        var (refresh, _) = RefreshCookie(login);
        var client = WithBearer(fx.Anonymous(), access);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/v1/auth/me")).StatusCode);

        var logout = await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/logout", refresh));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Contains("expires=thu, 01 jan 1970", RefreshCookie(logout).Header, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().SendAsync(SessionRequest("/admin/v1/auth/refresh", refresh))).StatusCode);
    }

    [Fact]
    public async Task A_password_reset_by_email_ends_every_session_clears_a_lock_and_notifies_the_owner()
    {
        var email = await fx.CreateUserAsync(UserRole.Finance, StrongPassword);
        var login = await Json(await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword }));
        var old = WithBearer(fx.Anonymous(), (string)login["accessToken"]!);
        for (var i = 0; i < 5; i++) await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "wrong-password-x" });

        var unknown = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/password/forgot", new { email = "nobody-" + email });
        var known = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/password/forgot", new { email });
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());

        var mail = await fx.Smtp.WaitForAsync(email, "Reset", fx.SendEmailAsync);
        Assert.Contains("https://console.tollgate.test/reset-password#token=", mail.TextBody);
        var reset = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/password/reset", new { token = TestSmtpServer.Token(mail), password = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/admin/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "a brand new passphrase" })).StatusCode);
        var notice = await fx.Smtp.WaitForAsync(email, "password was changed", fx.SendEmailAsync);
        Assert.DoesNotContain("token=", notice.TextBody);
    }

    [Fact]
    public async Task Only_administrators_manage_users()
    {
        foreach (var role in new[] { UserRole.Finance, UserRole.Security })
        {
            var client = await fx.As(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/v1/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/admin/v1/users", new { email = NewEmail(), name = "X", role = "administrator" })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().GetAsync("/admin/v1/users")).StatusCode);

        var admin = await fx.As(UserRole.Administrator);
        var list = await Json(await admin.GetAsync("/admin/v1/users"));
        Assert.Contains(list["items"]!.AsArray(), u => (bool)u!["demo"]! && (string?)u["role"] == "administrator");
        var invalid = await admin.PostAsJsonAsync("/admin/v1/users", new { email = "not-an-address", name = "", role = (string?)null });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await Json(invalid))["errors"]!;
        Assert.NotNull(errors["email"]);
        Assert.NotNull(errors["name"]);
        Assert.NotNull(errors["role"]);
    }

    [Fact]
    public async Task A_role_change_or_disabling_ends_the_users_sessions_and_a_disabled_user_cannot_sign_in()
    {
        var (id, email) = await InviteAsync(UserRole.Finance);
        var access = await ActivateAsync(email);
        var client = WithBearer(fx.Anonymous(), access);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/v1/auth/me")).StatusCode);

        var admin = await fx.As(UserRole.Administrator);
        var changed = await admin.PatchAsJsonAsync($"/admin/v1/users/{id}", new { role = "security" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("security", (string?)(await Json(changed))["role"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/v1/auth/me")).StatusCode);

        var relogin = await Json(await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword }));
        Assert.Equal("security", (string?)relogin["user"]!["role"]);

        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/admin/v1/users/{id}", new { disabled = true })).StatusCode);
        var right = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Forbidden, right.StatusCode);
        var wrong = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "not the password" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var forgot = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/password/forgot", new { email });
        Assert.Equal(HttpStatusCode.Accepted, forgot.StatusCode);

        await using var db = fx.OwnerDb();
        Assert.False(await db.EmailOutbox.AnyAsync(m => m.UserId == id && m.Kind == EmailKind.PasswordReset));
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.UserUpdated && e.TargetId == id));
    }

    [Fact]
    public async Task Administrators_cannot_demote_or_disable_themselves_or_change_demonstration_accounts()
    {
        var (id, email) = await InviteAsync(UserRole.Administrator);
        var self = WithBearer(fx.Anonymous(), await ActivateAsync(email));
        Assert.Equal(HttpStatusCode.Conflict, (await self.PatchAsJsonAsync($"/admin/v1/users/{id}", new { role = "finance" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await self.PatchAsJsonAsync($"/admin/v1/users/{id}", new { disabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await self.PatchAsJsonAsync($"/admin/v1/users/{id}", new { name = "Renamed Admin" })).StatusCode);

        await using var db = fx.OwnerDb();
        var demo = await db.Users.FirstAsync(u => u.IsDemo && u.Role == UserRole.Finance);
        Assert.Equal(HttpStatusCode.Conflict, (await self.PatchAsJsonAsync($"/admin/v1/users/{demo.Id}", new { disabled = true })).StatusCode);
    }

    [Fact]
    public async Task An_invitation_can_be_cancelled_before_it_is_accepted()
    {
        var (id, email) = await InviteAsync();
        await fx.Smtp.WaitForAsync(email, "invitation", fx.SendEmailAsync);
        var admin = await fx.As(UserRole.Administrator);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/admin/v1/users/{id}/invitation")).StatusCode);
        await using var db = fx.OwnerDb();
        Assert.False(await db.Users.AnyAsync(u => u.Id == id));
        Assert.False(await db.UserTokens.AnyAsync(t => t.UserId == id));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/admin/v1/users", new { email = "ANANYA.KRISHNAN@demo.tollgate.example", name = "Dup", role = "finance" })).StatusCode);
    }
}
