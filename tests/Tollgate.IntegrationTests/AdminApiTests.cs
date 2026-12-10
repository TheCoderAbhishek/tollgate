using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tollgate.Core.Model;

namespace Tollgate.IntegrationTests;

/// <summary>Teams, applications and keys (FR-KY-01..03, US-02) and the role table of PRD section 15.</summary>
[Collection(GatewayCollection.Name)]
public class AdminApiTests(GatewayFixture fx)
{
    private static async Task<JsonNode> Json(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
    private static string Unique(string stem) => $"{stem}-{Guid.NewGuid():N}"[..20];

    private async Task<(HttpClient Admin, Guid AppId, string AppName)> NewApplicationAsync()
    {
        var admin = await fx.As(UserRole.Administrator);
        var team = await admin.PostAsJsonAsync("/admin/v1/teams", new { name = Unique("Team"), costCentre = "CC-100" });
        Assert.Equal(HttpStatusCode.Created, team.StatusCode);
        var teamId = (Guid)(await Json(team))["id"]!;
        var name = Unique("app");
        var app = await admin.PostAsJsonAsync("/admin/v1/applications", new { name, teamId, description = "Integration test" });
        Assert.Equal(HttpStatusCode.Created, app.StatusCode);
        var body = await Json(app);
        Assert.Equal("default", (string?)body["policy"]!["name"]);
        return (admin, (Guid)body["id"]!, name);
    }

    [Theory]
    [InlineData("GET", "/admin/v1/teams", null, HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/admin/v1/teams", UserRole.Security, HttpStatusCode.OK)]
    [InlineData("GET", "/admin/v1/applications", UserRole.Finance, HttpStatusCode.OK)]
    [InlineData("POST", "/admin/v1/teams", UserRole.Finance, HttpStatusCode.Forbidden)]
    [InlineData("POST", "/admin/v1/teams", UserRole.Security, HttpStatusCode.Forbidden)]
    [InlineData("POST", "/admin/v1/applications", UserRole.Security, HttpStatusCode.Forbidden)]
    [InlineData("GET", "/admin/v1/auth/me", null, HttpStatusCode.Unauthorized)]
    public async Task The_role_table_decides_who_may_do_what(string method, string path, UserRole? role, HttpStatusCode expected)
    {
        var client = role is { } r ? await fx.As(r) : fx.Anonymous();
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") req.Content = JsonContent.Create(new { name = Unique("x") });
        Assert.Equal(expected, (await client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Key_lists_are_for_administrators_and_finance_but_not_security()
    {
        var (_, appId, _) = await NewApplicationAsync();
        Assert.Equal(HttpStatusCode.OK, (await (await fx.As(UserRole.Finance)).GetAsync($"/admin/v1/applications/{appId}/keys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await fx.As(UserRole.Security)).GetAsync($"/admin/v1/applications/{appId}/keys")).StatusCode);
        var finance = await fx.As(UserRole.Finance);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"/admin/v1/applications/{appId}/keys", new { name = "prod" })).StatusCode);
    }

    [Fact]
    public async Task A_key_secret_is_shown_once_and_stored_only_as_a_hash()
    {
        var (admin, appId, appName) = await NewApplicationAsync();
        var created = await admin.PostAsJsonAsync($"/admin/v1/applications/{appId}/keys", new { name = "production" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Contains("no-store", created.Headers.CacheControl!.ToString());
        var key = await Json(created);
        var secret = (string)key["secret"]!;
        var keyId = (Guid)key["id"]!;
        Assert.Matches("^tg_[0-9A-Za-z]{43}$", secret);
        Assert.Equal(secret[..12], (string?)key["prefix"]);

        // the list shows the prefix and never the secret
        var listText = await admin.GetStringAsync($"/admin/v1/applications/{appId}/keys");
        Assert.DoesNotContain(secret, listText);
        Assert.DoesNotContain("\"secret\"", listText);
        Assert.Equal("active", (string?)JsonNode.Parse(listText)![0]!["status"]);
        var app = await Json(await admin.GetAsync($"/admin/v1/applications/{appId}"));
        Assert.Equal(1, (int)app["activeKeys"]!);

        // the database has the SHA-256 of the secret, and the secret itself is in no table
        await using var db = fx.OwnerDb();
        var stored = await db.VirtualKeys.AsNoTracking().SingleAsync(k => k.Id == keyId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret))), stored.KeyHash);
        Assert.Equal(0, await CountRowsContainingAsync(secret));
        Assert.Equal(0, await CountRowsContainingAsync(stored.KeyHash[..32], except: "virtual_keys"));

        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.KeyCreated && e.TargetId == keyId);
        Assert.Equal($"{appName} · production", audit.TargetLabel);
        Assert.Contains(secret[..12], audit.After);
        Assert.Equal("Administrator", audit.ActorRole);
    }

    [Fact]
    public async Task Rotation_replaces_the_secret_and_revocation_is_final_and_idempotent()
    {
        var (admin, appId, _) = await NewApplicationAsync();
        var first = await Json(await admin.PostAsJsonAsync($"/admin/v1/applications/{appId}/keys", new { name = "prod" }));
        var keyId = (Guid)first["id"]!;

        var rotated = await admin.PostAsync($"/admin/v1/keys/{keyId}/rotate", null);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        Assert.Contains("no-store", rotated.Headers.CacheControl!.ToString());
        var second = await Json(rotated);
        Assert.NotEqual((string)first["secret"]!, (string)second["secret"]!);
        Assert.Equal(keyId, (Guid)second["id"]!);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/admin/v1/keys/{keyId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/admin/v1/keys/{keyId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/admin/v1/keys/{keyId}/rotate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/admin/v1/keys/{Guid.NewGuid()}")).StatusCode);

        var list = await Json(await admin.GetAsync($"/admin/v1/applications/{appId}/keys"));
        Assert.Equal("revoked", (string?)list[0]!["status"]);

        await using var db = fx.OwnerDb();
        var actions = await db.AuditEvents.AsNoTracking().Where(e => e.TargetId == keyId).Select(e => e.Action).ToListAsync();
        Assert.Equal(1, actions.Count(a => a == AuditActions.KeyCreated));
        Assert.Equal(1, actions.Count(a => a == AuditActions.KeyRotated));
        Assert.Equal(1, actions.Count(a => a == AuditActions.KeyRevoked));
    }

    [Fact]
    public async Task Invalid_input_is_a_validation_problem_and_duplicates_are_conflicts()
    {
        var admin = await fx.As(UserRole.Administrator);
        var teamName = Unique("Team");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/admin/v1/teams", new { name = teamName })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/admin/v1/teams", new { name = teamName })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/admin/v1/teams", new { name = "" })).StatusCode);

        var bad = await admin.PostAsJsonAsync("/admin/v1/applications", new { name = "Not A Slug", teamId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await Json(bad))["errors"]!;
        Assert.NotNull(errors["name"]);
        Assert.NotNull(errors["teamId"]);

        var (_, appId, appName) = await NewApplicationAsync();
        var teamId = (Guid)(await Json(await admin.GetAsync($"/admin/v1/applications/{appId}")))["team"]!["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/admin/v1/applications", new { name = appName, teamId })).StatusCode);

        var past = await admin.PostAsJsonAsync($"/admin/v1/applications/{appId}/keys", new { name = "old", expiresAt = DateTimeOffset.UtcNow.AddDays(-1) });
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/admin/v1/applications/{Guid.NewGuid()}/keys", new { name = "x" })).StatusCode);
    }

    [Fact]
    public async Task Lists_are_paged_and_the_seed_is_visible()
    {
        var finance = await fx.As(UserRole.Finance);
        var page = await Json(await finance.GetAsync("/admin/v1/teams?page=1&pageSize=2"));
        Assert.Equal(2, page["items"]!.AsArray().Count);
        Assert.True((int)page["total"]! >= 5);
        var teams = await Json(await finance.GetAsync("/admin/v1/teams?pageSize=100"));
        Assert.Contains(teams["items"]!.AsArray(), t => (string?)t!["name"] == "Payments");
    }

    /// <summary>Rows of any table in the schema whose text form contains <paramref name="needle"/>.</summary>
    private async Task<long> CountRowsContainingAsync(string needle, string? except = null)
    {
        await using var conn = new NpgsqlConnection(fx.OwnerConnection);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public'", conn))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        long total = 0;
        foreach (var t in tables.Where(t => t != except))
        {
            await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM \"{t}\" x WHERE x::text LIKE '%' || @n || '%'", conn);
            cmd.Parameters.AddWithValue("n", needle);
            total += (long)(await cmd.ExecuteScalarAsync())!;
        }
        return total;
    }
}
