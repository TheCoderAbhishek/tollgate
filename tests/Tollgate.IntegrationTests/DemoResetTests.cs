using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;
using Tollgate.Core.Model;
using Tollgate.Gateway.Hosting;
using Tollgate.Infrastructure.Data;

namespace Tollgate.IntegrationTests;

/// <summary>
/// The nightly reset of the demonstration ("tollgate reset-demo"), on a database of its own: it empties everything but the
/// migration history and the benchmark runs, seeds again, and never runs unless the demonstration is enabled.
/// </summary>
public sealed class DemoResetTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("tollgate").WithUsername("tollgate_owner").WithPassword(Convert.ToHexString(Guid.NewGuid().ToByteArray())).Build();

    public Task InitializeAsync() => _db.StartAsync();
    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private async Task<int> MaintainAsync(bool reset, bool demo)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = _db.GetConnectionString(),
            ["Demo:Enabled"] = demo ? "true" : "false",
        });
        builder.AddTollgate(maintenanceOnly: true);
        await using var host = builder.Build();
        return await host.Services.RunMaintenanceAsync(reset);
    }

    private TollgateDbContext Db()
    {
        var options = new DbContextOptionsBuilder<TollgateDbContext>();
        options.UseTollgate(_db.GetConnectionString());
        return new TollgateDbContext(options.Options);
    }

    [Fact]
    public async Task The_reset_deletes_the_demonstration_data_and_seeds_it_again_keeping_benchmark_runs()
    {
        Assert.Equal(0, await MaintainAsync(reset: false, demo: true));
        Guid firstTeam, extraTeam;
        await using (var db = Db())
        {
            firstTeam = (await db.Teams.OrderBy(t => t.Name).FirstAsync()).Id;
            var extra = new Team { Name = "Added during a demonstration", CreatedAt = DateTimeOffset.UtcNow };
            db.Teams.Add(extra);
            db.BenchmarkRuns.Add(new BenchmarkRun { Kind = "load", Metrics = "{}", CreatedAt = DateTimeOffset.UtcNow, GatePassed = true });
            await db.SaveChangesAsync();
            extraTeam = extra.Id;
        }

        Assert.Equal(0, await MaintainAsync(reset: true, demo: true));

        await using (var db = Db())
        {
            var teams = await db.Teams.ToListAsync();
            Assert.Equal(5, teams.Count); // the seed, again, with new ids
            Assert.DoesNotContain(teams, t => t.Id == extraTeam || t.Id == firstTeam);
            Assert.Equal(1, await db.BenchmarkRuns.CountAsync());
            Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(3, await db.Users.CountAsync());
        }
    }

    [Fact]
    public async Task The_reset_refuses_to_run_without_the_demonstration()
    {
        Assert.Equal(0, await MaintainAsync(reset: false, demo: true));
        int teams;
        await using (var db = Db()) teams = await db.Teams.CountAsync();

        Assert.Equal(2, await MaintainAsync(reset: true, demo: false));

        await using (var db = Db()) Assert.Equal(teams, await db.Teams.CountAsync());
    }
}
