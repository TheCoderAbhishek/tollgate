using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Auth;
using Tollgate.Core.Model;

namespace Tollgate.IntegrationTests;

/// <summary>Console sign-in: FR-AD-01, FR-AD-03 and the S-01 behaviour.</summary>
[Collection(GatewayCollection.Name)]
public class SignInTests(GatewayFixture fx)
{
    private static async Task<JsonNode> Json(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    [Theory]
    [InlineData(UserRole.Administrator, "ananya.krishnan@demo.tollgate.example")]
    [InlineData(UserRole.Finance, "marcus.hill@demo.tollgate.example")]
    [InlineData(UserRole.Security, "lena.vogel@demo.tollgate.example")]
    public async Task Each_role_has_a_demonstration_user_and_me_reports_it(UserRole role, string email)
    {
        var client = await fx.As(role);
        var me = await Json(await client.GetAsync("/admin/v1/auth/me"));
        Assert.Equal(email, (string?)me["email"]);
        Assert.Equal(role.ToString(), (string?)me["role"], ignoreCase: true);
    }

    [Fact]
    public async Task A_seeded_user_signs_in_with_a_password_and_gets_a_15_minute_bearer_token()
    {
        var r = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email = "Marcus.Hill@demo.tollgate.example ", password = fx.DemoPassword });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await Json(r);
        Assert.Equal("Bearer", (string?)body["tokenType"]);
        Assert.Equal("finance", (string?)body["user"]!["role"]);
        var expires = DateTimeOffset.Parse((string)body["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(13), TimeSpan.FromMinutes(16));
    }

    [Fact]
    public async Task Wrong_password_and_unknown_address_get_the_same_answer_and_both_are_audited()
    {
        var email = await fx.CreateUserAsync(UserRole.Finance, "right-password-1");
        var wrong = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "wrong-password" });
        var unknown = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email = "nobody-" + email, password = "wrong-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        var a = await Json(wrong);
        var b = await Json(unknown);
        Assert.Equal((string?)a["detail"], (string?)b["detail"]);
        Assert.Null(a["attemptsLeft"]);

        await using var db = fx.OwnerDb();
        var masked = SignInPolicy.MaskEmail(email);
        var failures = await db.AuditEvents.Where(e => e.Action == AuditActions.SignInFailed && e.ActorLabel == masked).ToListAsync();
        Assert.Single(failures);
        Assert.DoesNotContain(email, failures[0].ActorLabel + failures[0].After);
        Assert.Contains("wrong_password", failures[0].After);
    }

    [Fact]
    public async Task Five_failures_lock_the_account_and_the_right_password_is_then_refused_with_423()
    {
        var email = await fx.CreateUserAsync(UserRole.Security, "right-password-2");
        var client = fx.Anonymous();
        for (var i = 1; i <= 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "nope" })).StatusCode);
        Assert.Equal((HttpStatusCode)423, (await client.PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "nope" })).StatusCode);

        var locked = await client.PostAsJsonAsync("/admin/v1/auth/login", new { email, password = "right-password-2" });
        Assert.Equal((HttpStatusCode)423, locked.StatusCode);
        Assert.NotNull((await Json(locked))["lockedUntil"]);
    }

    [Fact]
    public async Task Missing_credentials_are_a_validation_problem()
    {
        var r = await fx.Anonymous().PostAsJsonAsync("/admin/v1/auth/login", new { email = "" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task A_forged_token_is_refused()
    {
        var client = fx.Anonymous();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task The_database_holds_password_hashes_only()
    {
        await using var db = fx.OwnerDb();
        var hashes = await db.Users.Where(u => u.PasswordHash != null).Select(u => u.PasswordHash!).ToListAsync();
        Assert.All(hashes, h => Assert.NotEqual(fx.DemoPassword, h));
        Assert.All(hashes, h => Assert.True(h.Length > 60));
    }
}
