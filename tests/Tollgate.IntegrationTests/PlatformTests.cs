using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tollgate.Infrastructure.Data;

namespace Tollgate.IntegrationTests;

/// <summary>Schema, privileges and the operational endpoints.</summary>
[Collection(GatewayCollection.Name)]
public class PlatformTests(GatewayFixture fx)
{
    [Fact]
    public async Task The_migrations_match_the_model()
    {
        await using var db = fx.OwnerDb();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges(), "the model changed without a migration: run dotnet ef migrations add");
    }

    [Fact]
    public async Task The_ledger_is_partitioned_by_month_with_a_default_partition()
    {
        await using var conn = new NpgsqlConnection(fx.OwnerConnection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent WHERE p.relname = 'requests'", conn);
        var partitions = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) partitions.Add(r.GetString(0));
        Assert.Contains("requests_default", partitions);
        Assert.Contains($"requests_y{DateTime.UtcNow:yyyy}m{DateTime.UtcNow:MM}", partitions);
        Assert.True(partitions.Count >= 4, string.Join(", ", partitions)); // default, this month and two ahead
    }

    [Theory]
    [InlineData("teams", "UPDATE", true)]
    [InlineData("virtual_keys", "UPDATE", true)]
    [InlineData("requests", "INSERT", true)]
    [InlineData("requests", "SELECT", true)]
    [InlineData("requests", "UPDATE", false)]
    [InlineData("requests", "DELETE", false)]
    [InlineData("audit_events", "INSERT", true)]
    [InlineData("audit_events", "UPDATE", false)]
    [InlineData("audit_events", "DELETE", false)]
    [InlineData("guardrail_events", "UPDATE", false)]
    [InlineData("benchmark_runs", "DELETE", false)]
    [InlineData("__ef_migrations_history", "INSERT", false)]
    public async Task The_application_role_may_only_append_to_the_ledger_and_the_audit_trail(string table, string privilege, bool granted)
    {
        await using var conn = new NpgsqlConnection(fx.OwnerConnection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT has_table_privilege(@role, @table, @privilege)", conn);
        cmd.Parameters.AddWithValue("role", GatewayFixture.AppRole);
        cmd.Parameters.AddWithValue("table", table);
        cmd.Parameters.AddWithValue("privilege", privilege);
        Assert.Equal(granted, (bool)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Changing_the_audit_trail_as_the_application_role_fails()
    {
        await using var conn = new NpgsqlConnection(fx.AppConnection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE audit_events SET reason = 'tampered'", conn);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        Assert.Contains("audit_events", TollgateDbContext.AppendOnlyTables);
    }

    [Fact]
    public async Task Health_and_the_api_description_are_public()
    {
        var client = fx.Anonymous();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        var openApi = await client.GetStringAsync("/openapi/v1.json");
        Assert.Contains("/admin/v1/auth/login", openApi);
        Assert.Contains("/admin/v1/applications/{applicationId}/keys", openApi);
    }
}
