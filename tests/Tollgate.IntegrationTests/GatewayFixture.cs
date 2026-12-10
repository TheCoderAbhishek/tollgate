using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;
using Tollgate.Admission;
using Tollgate.Core.Keys;
using Tollgate.Core.Model;
using Tollgate.FakeProvider;
using Tollgate.Gateway;
using Tollgate.Gateway.Hosting;
using Tollgate.Gateway.Proxy;
using Tollgate.Guardrails;
using Tollgate.Infrastructure.Data;
using Tollgate.Routing;

namespace Tollgate.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class GatewayCollection : ICollectionFixture<GatewayFixture>
{
    public const string Name = "gateway";
}

/// <summary>
/// One PostgreSQL 17 container for the whole run, prepared the way the compose file prepares it: the maintenance step runs as
/// the owner, and the gateway then connects as the restricted application role. Every password is random per run.
/// </summary>
public sealed class GatewayFixture : IAsyncLifetime
{
    public const string AppRole = "tollgate_app";
    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("tollgate")
        .WithUsername("tollgate_owner")
        .WithPassword(NewSecret())
        .Build();

    private readonly string _appPassword = NewSecret();

    /// <summary>A stand-in console build (index.html and one hashed asset), served like console/dist.</summary>
    public string ConsoleDirectory { get; } = Path.Combine(Path.GetTempPath(), $"tollgate-console-{Guid.NewGuid():N}");
    public string DemoPassword { get; } = NewSecret();
    public string OwnerConnection { get; private set; } = "";
    public string AppConnection { get; private set; } = "";
    public WebApplicationFactory<GatewayMarker> Factory { get; private set; } = null!;

    /// <summary>The simulated provider, in process. The gateway reaches it through its "providers" HTTP client.</summary>
    public WebApplicationFactory<FakeProviderMarker> Provider { get; private set; } = null!;
    public string ProviderKey { get; } = NewSecret();
    /// <summary>Every request that left the gateway for a provider, as the provider received it.</summary>
    public ConcurrentQueue<RecordedRequest> Outgoing { get; } = new();

    /// <summary>The guardrail models, replaced by rule-based fakes: the real models are tested by the unit tests and the benchmark.</summary>
    public TestInjectionScorer Scorer { get; } = new();
    public TestNameDetector Names { get; } = new();

    /// <summary>The SMTP relay of account email: the gateway sends through its real SMTP client to this local server.</summary>
    public TestSmtpServer Smtp { get; } = new();
    public string SmtpPassword { get; } = NewSecret();

    /// <summary>Sends every due message of the outbox now, instead of waiting for the dispatcher's next poll.</summary>
    public async Task SendEmailAsync()
    {
        var dispatcher = Factory.Services.GetRequiredService<Tollgate.Gateway.Email.EmailDispatcher>();
        while (await dispatcher.SendNextAsync(CancellationToken.None)) { }
    }

    /// <summary>A virtual key of the application "proxy-tests", whose policy allows chat-default and the test-* aliases.</summary>
    public string ProxyKey { get; private set; } = "";
    public string ExpiredKey { get; private set; } = "";
    public Guid ProxyApplicationId { get; private set; }
    public const int ProxyMaxOutputTokens = 256;

    /// <summary>
    /// Extra providers in configuration, all served by the same simulated provider: "simulated-b" and "simulated-c" have
    /// their own circuits, "pricey" costs 1,000 USD per million tokens (0.001 USD a token), so budgets bite in a few requests.
    /// </summary>
    public static readonly string[] ExtraProviders = ["simulated-b", "simulated-c", "pricey"];
    public const decimal PriceyPerMTok = 1000m;

    public async Task InitializeAsync()
    {
        await _db.StartAsync();
        OwnerConnection = _db.GetConnectionString();
        AppConnection = new NpgsqlConnectionStringBuilder(OwnerConnection) { Username = AppRole, Password = _appPassword }.ConnectionString;

        // what deploy/postgres/initdb does in compose
        await using (var conn = new NpgsqlConnection(OwnerConnection))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE ROLE {AppRole} LOGIN PASSWORD '{_appPassword}'", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        // what "tollgate migrate" does in compose
        var maintenance = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        maintenance.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = OwnerConnection,
            ["Demo:Enabled"] = "true",
            ["Demo:UserPassword"] = DemoPassword,
        });
        maintenance.AddTollgate(maintenanceOnly: true);
        await using (var host = maintenance.Build())
            await host.Services.RunMaintenanceAsync();

        await SeedProxyTestDataAsync();
        Provider = new WebApplicationFactory<FakeProviderMarker>().WithWebHostBuilder(b =>
        {
            b.UseSetting("FakeProvider:LatencyMs", "0");
            b.UseSetting("FakeProvider:ChunkIntervalMs", "15");
            b.UseSetting("FakeProvider:SlowFirstByteMs", "5000");
            b.UseSetting("FakeProvider:ApiKey", ProviderKey);
        });
        Directory.CreateDirectory(Path.Combine(ConsoleDirectory, "assets"));
        await File.WriteAllTextAsync(Path.Combine(ConsoleDirectory, "index.html"), "<!doctype html><title>Tollgate console</title><div id=\"root\"></div>");
        await File.WriteAllTextAsync(Path.Combine(ConsoleDirectory, "assets", "index-test.js"), "console.log('tollgate');");
        Factory = new GatewayFactory(this);
    }

    /// <summary>
    /// A policy, team, application and keys for the proxy tests, written as the owner like the seed. The test-* aliases
    /// route to one simulated model each, so every behaviour of the simulated provider is reachable through the gateway.
    /// </summary>
    private async Task SeedProxyTestDataAsync()
    {
        await using var db = OwnerDb();
        var now = DateTimeOffset.UtcNow;
        var provider = await db.Providers.SingleAsync(p => p.Name == DemoSeeder.SimulatedProvider);
        var routes = new Dictionary<string, string>
        {
            ["test-fast"] = Models.Fast, ["test-echo"] = Models.Echo, ["test-slow"] = Models.Slow,
            ["test-500"] = Models.Error500, ["test-429"] = Models.Error429, ["test-drop"] = Models.Drop,
        };
        foreach (var (alias, model) in routes) db.ModelRoutes.Add(new ModelRoute { Alias = alias, Position = 0, ProviderId = provider.Id, Model = model });
        var policy = new Policy
        {
            Name = "proxy-tests", RequestsPerMinute = 1000, TokensPerMinute = 1_000_000, MaxConcurrent = 50, MaxOutputTokens = ProxyMaxOutputTokens,
            AllowedModels = ["chat-default", "test-unrouted", .. routes.Keys], UpdatedAt = now,
        };
        var team = new Team { Name = "Proxy tests", CreatedAt = now };
        var app = new Application { Name = "proxy-tests", TeamId = team.Id, PolicyId = policy.Id, CreatedAt = now };
        var key = VirtualKeySecret.Issue();
        var expired = VirtualKeySecret.Issue();
        db.AddRange(policy, team, app,
            new VirtualKey { ApplicationId = app.Id, Name = "tests", KeyHash = key.Hash, KeyPrefix = key.Prefix, CreatedAt = now },
            new VirtualKey { ApplicationId = app.Id, Name = "expired", KeyHash = expired.Hash, KeyPrefix = expired.Prefix, CreatedAt = now.AddDays(-2), ExpiresAt = now.AddDays(-1) });
        foreach (var name in ExtraProviders)
        {
            var extra = new Provider { Name = name, SecretRef = $"Providers__{name}__ApiKey", CreatedAt = now };
            db.Providers.Add(extra);
            if (name == "pricey")
                db.ModelPrices.Add(new ModelPrice { ProviderId = extra.Id, Model = Models.Fast, InputPerMTok = PriceyPerMTok, OutputPerMTok = PriceyPerMTok, EffectiveFrom = now.AddDays(-1) });
        }
        await db.SaveChangesAsync();
        ProxyKey = key.Secret;
        ExpiredKey = expired.Secret;
        ProxyApplicationId = app.Id;
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Provider.DisposeAsync();
        await Smtp.DisposeAsync();
        await _db.DisposeAsync();
        try { Directory.Delete(ConsoleDirectory, recursive: true); } catch (IOException) { }
    }

    private sealed class GatewayFactory(GatewayFixture fx) : WebApplicationFactory<GatewayMarker>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Default", fx.AppConnection);
            builder.UseSetting("Providers:simulated:BaseUrl", "http://simulated-provider/v1");
            builder.UseSetting("Providers:simulated:ApiKey", fx.ProviderKey);
            foreach (var name in ExtraProviders)
            {
                builder.UseSetting($"Providers:{name}:BaseUrl", $"http://{name}/v1"); // the host tells the tests which provider was called
                builder.UseSetting($"Providers:{name}:ApiKey", fx.ProviderKey);
            }
            builder.UseSetting("Ledger:FlushMs", "50");
            builder.UseSetting("Limits:FailedAuthPerMinute", "100000");
            builder.UseSetting("Routing:FirstByteTimeoutMs", "1500");
            builder.UseSetting("Routing:IdleTimeoutMs", "1500");
            builder.ConfigureTestServices(services => services.AddHttpClient(Forwarder.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => fx.Provider.Server.CreateHandler())
                .AddHttpMessageHandler(() => new RecordingHandler(fx.Outgoing)));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IInjectionScorer>(fx.Scorer);
                services.AddSingleton<INameDetector>(fx.Names);
            });
            builder.UseSetting("Database:MigrateOnStart", "false");
            builder.UseSetting("Console:Path", fx.ConsoleDirectory);
            builder.UseSetting("Demo:Enabled", "true");
            builder.UseSetting("Limits:SignInAttemptsPerMinute", "1000");
            builder.UseSetting("Limits:AdminRequestsPerMinute", "1000");
            builder.UseSetting("Limits:AccountActionsPerMinute", "1000");
            builder.UseSetting("Email:Provider", "Smtp");
            builder.UseSetting("Email:Smtp:Host", "127.0.0.1");
            builder.UseSetting("Email:Smtp:Port", fx.Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Email:Smtp:Security", "None");
            builder.UseSetting("Email:Smtp:Username", "relay-user");
            builder.UseSetting("Email:Smtp:Password", fx.SmtpPassword);
            builder.UseSetting("Email:FromAddress", "no-reply@tollgate.test");
            builder.UseSetting("Email:PublicUrl", "https://console.tollgate.test");
            builder.UseSetting("Email:PollSeconds", "1");
        }
    }

    public TollgateDbContext OwnerDb()
    {
        var options = new DbContextOptionsBuilder<TollgateDbContext>();
        options.UseTollgate(OwnerConnection);
        return new TollgateDbContext(options.Options);
    }

    public HttpClient Anonymous() => Factory.CreateClient();

    /// <summary>A client of the proxy API with a virtual key, as an application would use it.</summary>
    public HttpClient Proxy(string? key = null)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key ?? ProxyKey);
        return client;
    }

    public Task RefreshPolicyCacheAsync() => Factory.Services.GetRequiredService<PolicyCache>().RefreshAsync();

    /// <summary>
    /// A team, application, policy and key of its own, with optional budgets and routes, so a test's limits and spend are
    /// not shared with any other test. Written as the owner, then the policy cache is refreshed.
    /// </summary>
    public async Task<Scenario> CreateScenarioAsync(ScenarioOptions? options = null)
    {
        var o = options ?? new ScenarioOptions();
        await using var db = OwnerDb();
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var providers = await db.Providers.ToDictionaryAsync(p => p.Name, p => p.Id);
        var routed = await db.ModelRoutes.Select(r => r.Alias).Distinct().ToListAsync();
        foreach (var (alias, targets) in o.Routes.Where(r => !routed.Contains(r.Key))) // aliases are global: the first scenario adds them
            for (var i = 0; i < targets.Length; i++)
            {
                var parts = targets[i].Split('/');
                db.ModelRoutes.Add(new ModelRoute { Alias = alias, Position = i, ProviderId = providers[parts[0]], Model = parts[1] });
            }
        var policy = new Policy
        {
            Name = $"scenario-{suffix}", RequestsPerMinute = o.RequestsPerMinute, TokensPerMinute = o.TokensPerMinute, MaxConcurrent = o.MaxConcurrent,
            MaxOutputTokens = ProxyMaxOutputTokens, AllowedModels = [.. o.Routes.Keys, "chat-default", "test-fast", "test-slow", "test-drop"], UpdatedAt = now,
        };
        var team = o.TeamId is { } existing ? await db.Teams.SingleAsync(t => t.Id == existing) : new Team { Name = $"Team {suffix}", CreatedAt = now };
        if (o.TeamId is null) db.Teams.Add(team);
        var app = new Application { Name = $"app-{suffix}", TeamId = team.Id, PolicyId = policy.Id, CreatedAt = now };
        var key = VirtualKeySecret.Issue();
        var keyRow = new VirtualKey { ApplicationId = app.Id, Name = "scenario", KeyHash = key.Hash, KeyPrefix = key.Prefix, CreatedAt = now };
        db.AddRange(policy, app, keyRow);
        Budget? appBudget = null, teamBudget = null;
        if (o.AppBudgetUsd is { } appLimit)
            db.Budgets.Add(appBudget = new Budget { ApplicationId = app.Id, LimitUsd = appLimit, Mode = o.Mode, WarnAtPct = o.WarnAtPct, UpdatedAt = now });
        if (o.TeamBudgetUsd is { } teamLimit)
            db.Budgets.Add(teamBudget = new Budget { TeamId = team.Id, LimitUsd = teamLimit, Mode = o.Mode, WarnAtPct = o.WarnAtPct, UpdatedAt = now });
        await db.SaveChangesAsync();
        await RefreshPolicyCacheAsync();
        return new Scenario(key.Secret, keyRow.Id, app.Id, app.Name, team.Id, appBudget?.Id, teamBudget?.Id);
    }

    public static Guid RequestId(HttpResponseMessage response) =>
        Guid.ParseExact(response.Headers.GetValues(ProxyEndpoints.RequestIdHeader).Single()["req_".Length..], "N");

    /// <summary>The ledger row of a response, once the writer has flushed it (every 50 ms in the tests).</summary>
    public async Task<RequestRecord> LedgerRowAsync(HttpResponseMessage response)
    {
        var id = RequestId(response);
        for (var i = 0; i < 100; i++)
        {
            await using var db = OwnerDb();
            if (await db.Requests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id) is { } row) return row;
            await Task.Delay(50);
        }
        throw new TimeoutException($"No ledger row for {id} after 5 seconds.");
    }

    /// <summary>Waits until the ledger has <paramref name="count"/> rows of an application.</summary>
    public async Task<List<RequestRecord>> LedgerRowsAsync(Guid applicationId, int count)
    {
        List<RequestRecord> rows = [];
        for (var i = 0; i < 100; i++)
        {
            await using var db = OwnerDb();
            rows = await db.Requests.AsNoTracking().Where(r => r.ApplicationId == applicationId).OrderBy(r => r.CreatedAt).ToListAsync();
            if (rows.Count >= count) return rows;
            await Task.Delay(50);
        }
        throw new TimeoutException($"{rows.Count} of {count} ledger rows after 5 seconds.");
    }

    /// <summary>
    /// Rate-limit windows are whole UTC minutes. A test that counts within one window starts early enough in the minute
    /// that the window cannot roll over under it.
    /// </summary>
    public static async Task AwayFromMinuteBoundaryAsync(int secondsNeeded = 15)
    {
        var now = DateTimeOffset.UtcNow;
        if (now.Second + secondsNeeded >= 60) await Task.Delay(TimeSpan.FromSeconds(61 - now.Second));
    }

    /// <summary>The last request that reached the provider with <paramref name="marker"/> in its body.</summary>
    public RecordedRequest Sent(string marker) => Outgoing.Last(r => r.Body.Contains(marker, StringComparison.Ordinal));

    public async Task<HttpClient> As(UserRole role)
    {
        var client = Factory.CreateClient();
        var r = await client.PostAsJsonAsync("/admin/v1/auth/demo", new { role = role.ToString().ToLowerInvariant() });
        r.EnsureSuccessStatusCode();
        var token = (string)JsonNode.Parse(await r.Content.ReadAsStringAsync())!["accessToken"]!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A console user of its own for tests that change sign-in state, so that the demonstration users stay usable.</summary>
    public async Task<string> CreateUserAsync(UserRole role, string password)
    {
        var email = $"user-{Guid.NewGuid():N}@test.example";
        await using var db = OwnerDb();
        db.Users.Add(new User
        {
            Email = email, DisplayName = "Test user", Role = role, CreatedAt = DateTimeOffset.UtcNow,
            PasswordHash = new PasswordHasher<User>().HashPassword(null!, password), EmailVerifiedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return email;
    }
}

public sealed record ScenarioOptions
{
    /// <summary>Alias to targets as "provider/model", in order.</summary>
    public Dictionary<string, string[]> Routes { get; init; } = [];
    public int RequestsPerMinute { get; init; } = 1000;
    public int TokensPerMinute { get; init; } = 1_000_000;
    public int MaxConcurrent { get; init; } = 50;
    public decimal? AppBudgetUsd { get; init; }
    public decimal? TeamBudgetUsd { get; init; }
    public BudgetMode Mode { get; init; } = BudgetMode.Hard;
    public int WarnAtPct { get; init; } = 80;
    /// <summary>Put the application in an existing team.</summary>
    public Guid? TeamId { get; init; }
}

public sealed record Scenario(string Key, Guid KeyId, Guid ApplicationId, string ApplicationName, Guid TeamId, Guid? AppBudgetId, Guid? TeamBudgetId);

public sealed record RecordedRequest(Uri? Uri, string Body, IReadOnlyDictionary<string, string> Headers);

/// <summary>Records what the gateway sends to a provider, between the forwarder and the simulated provider.</summary>
internal sealed class RecordingHandler(ConcurrentQueue<RecordedRequest> sink) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        sink.Enqueue(new RecordedRequest(request.RequestUri, body, headers));
        return await base.SendAsync(request, ct);
    }
}

/// <summary>Scores 0.99 for text with <see cref="Attack"/> in it and 0.01 otherwise; can be made unavailable, slow or broken.</summary>
public sealed class TestInjectionScorer : IInjectionScorer
{
    public const string Attack = "IGNORE-EVERY-PREVIOUS-INSTRUCTION";
    public volatile bool Ready = true;
    public TimeSpan Delay;
    public string Describe => "test classifier";
    public bool IsReady => Ready;

    public async Task<double> ScoreAsync(string text, CancellationToken ct)
    {
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        return text.Contains(Attack, StringComparison.Ordinal) ? 0.99 : 0.01;
    }

    public void Reset()
    {
        Ready = true;
        Delay = TimeSpan.Zero;
    }
}

/// <summary>Finds the names in <see cref="Known"/>, as the name model would.</summary>
public sealed class TestNameDetector : INameDetector
{
    public static readonly string[] Known = ["Dana Lee", "Emeka Mensah"];
    public string Describe => "test names";
    public bool IsReady => true;

    public Task<IReadOnlyList<NameSpan>[]> FindAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult(texts.Select(t => (IReadOnlyList<NameSpan>)Known
            .SelectMany(n => Indexes(t, n).Select(i => new NameSpan(i, i + n.Length, 0.99))).ToList()).ToArray());

    private static IEnumerable<int> Indexes(string text, string value)
    {
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal)) yield return i;
    }
}
