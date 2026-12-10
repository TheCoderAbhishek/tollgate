using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Tollgate.Accounting;
using Tollgate.Admission;
using Tollgate.Core.Model;
using Tollgate.Gateway.Admin;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Email;
using Tollgate.Gateway.Proxy;
using Tollgate.Guardrails;
using Tollgate.Infrastructure.Data;
using Tollgate.Routing;

namespace Tollgate.Gateway.Hosting;

/// <summary>Composition root. Program.cs only chooses between serving, the maintenance step and the container health probe.</summary>
public static class TollgateHost
{
    public const string AdminLimiter = "admin";

    public static void AddTollgate(this WebApplicationBuilder builder, bool maintenanceOnly)
    {
        var config = builder.Configuration;
        var services = builder.Services;
        services.Configure<DatabaseOptions>(config.GetSection(DatabaseOptions.Section));
        services.Configure<DemoOptions>(config.GetSection(DemoOptions.Section));
        services.Configure<LimitsOptions>(config.GetSection(LimitsOptions.Section));
        var limits = config.GetSection(LimitsOptions.Section).Get<LimitsOptions>() ?? new();
        var demo = config.GetSection(DemoOptions.Section).Get<DemoOptions>() ?? new();
        var jwt = config.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new();

        var connection = config.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is not set (environment variable ConnectionStrings__Default).");
        services.AddDbContext<TollgateDbContext>(o => o.UseTollgate(connection));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<DatabaseMaintenance>();
        services.AddScoped<DemoSeeder>();
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddHttpContextAccessor();
        services.AddScoped<AuditTrail>();

        // proxy path: the policy cache, key authentication and the forwarder
        services.Configure<PolicyCacheOptions>(config.GetSection(PolicyCacheOptions.Section));
        services.AddSingleton<PolicyCache>();
        services.AddScoped<ISnapshotSource, DbSnapshotSource>();
        services.AddSingleton<KeyAuthenticator>();
        if (!maintenanceOnly) services.AddHostedService<PolicyCacheRefresher>();
        services.Configure<RoutingOptions>(config.GetSection(RoutingOptions.Section));
        services.Configure<ProvidersOptions>(o =>
        {
            foreach (var provider in config.GetSection(ProvidersOptions.Section).GetChildren())
                o.Endpoints[provider.Key] = provider.Get<ProviderEndpoint>() ?? new();
        });
        services.AddSingleton<ProviderRegistry>();
        services.AddSingleton<Forwarder>();
        services.Configure<CircuitBreakerOptions>(config.GetSection(CircuitBreakerOptions.Section));
        services.AddSingleton<CircuitBreaker>();

        // admission and accounting: rate limits, budgets with reservations, and the ledger writer
        services.AddSingleton<KeyRateLimiter>();
        services.AddSingleton<FailedAuthLimiter>();
        services.AddSingleton<BudgetTracker>();
        services.AddScoped<ISpendSource, DbSpendSource>();
        services.Configure<LedgerOptions>(config.GetSection(LedgerOptions.Section));
        services.AddSingleton<LedgerWriter>();
        services.AddScoped<ILedgerSink, DbLedgerSink>();
        if (!maintenanceOnly) services.AddHostedService(sp => sp.GetRequiredService<LedgerWriter>());
        // the guard stage: pattern guardrails and the two in-process models, loaded off the request path (PRD section 14)
        services.Configure<GuardrailOptions>(config.GetSection(GuardrailOptions.Section));
        var contentRoot = builder.Environment.ContentRootPath;
        services.PostConfigure<GuardrailOptions>(o =>
        {
            // a relative model path is relative to the gateway project (appsettings.Development.json), not the shell
            static string? Rooted(string? path, string root) => string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(root, path));
            o.InjectionModel = Rooted(o.InjectionModel, contentRoot);
            o.NamesModel = Rooted(o.NamesModel, contentRoot);
        });
        services.AddSingleton<IInjectionScorer, OnnxInjectionScorer>();
        services.AddSingleton<INameDetector, OnnxNameDetector>();
        services.AddSingleton<GuardrailPipeline>();
        services.AddSingleton<GuardrailModelLoader>();
        if (!maintenanceOnly) services.AddHostedService(sp => sp.GetRequiredService<GuardrailModelLoader>());
        services.AddSingleton<ProxyServices>();
        var routing = config.GetSection(RoutingOptions.Section).Get<RoutingOptions>() ?? new();
        services.AddHttpClient(Forwarder.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(routing.ConnectTimeoutMs),
                AllowAutoRedirect = false, // a provider cannot send the gateway to another address (ADR-10)
                UseCookies = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // console authentication: JWT bearer tokens issued at sign-in
        using var bootLog = LoggerFactory.Create(l => l.AddConsole());
        var key = TokenIssuer.ResolveKey(jwt, allowEphemeral: maintenanceOnly || demo.Enabled || builder.Environment.IsDevelopment(), bootLog.CreateLogger("Tollgate.Startup"));
        services.AddSingleton(sp => new TokenIssuer(key, jwt, sp.GetRequiredService<TimeProvider>()));
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o => TokenIssuer.ConfigureBearer(o, key));
        services.AddAuthorization(Capabilities.Register);
        services.AddMemoryCache();
        services.Configure<ConsoleSessionOptions>(config.GetSection(ConsoleSessionOptions.Section));
        services.AddScoped<SessionStore>();
        services.AddSingleton(new Keyring(key.Key));
        services.AddScoped<OneTimeTokens>();

        // account email (D-61): invitations, password resets and notices, sent from the outbox by the dispatcher
        var email = (config.GetSection(EmailOptions.Section).Get<EmailOptions>() ?? new()).Normalise();
        services.AddSingleton(email);
        services.AddSingleton<IEmailSender>(email.Provider == EmailProvider.PickupDirectory ? new PickupDirectoryEmailSender(email) : new SmtpEmailSender(email));
        if (!maintenanceOnly)
        {
            var production = !builder.Environment.IsDevelopment() && !demo.Enabled;
            var problems = email.Problems(production).ToList();
            if (problems.Count > 0) throw new InvalidOperationException("Email settings are not usable: " + string.Join(" ", problems));
            services.AddSingleton<EmailDispatcher>();
            services.AddHostedService(sp => sp.GetRequiredService<EmailDispatcher>());
        }

        // the demonstration's live traffic (PRD section 19.1), only for the service and only when asked for
        if (!maintenanceOnly && demo.Enabled && demo.Traffic.RequestsPerMinute > 0)
        {
            services.AddHttpClient(DemoTrafficGenerator.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
            var material = DemoTrafficGenerator.Material(key.Key);
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<DemoTrafficGenerator>(sp, material));
        }

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await Results.Problem(statusCode: 429, title: "Too many requests", detail: "Slow down and retry after the interval in Retry-After.")
                    .ExecuteAsync(ctx.HttpContext);
            };
            o.AddPolicy(AuthEndpoints.SignInLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.SignInAttemptsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(AuthEndpoints.AccountLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.AccountActionsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(AuthEndpoints.SessionLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.SessionRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(AdminLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.UserId()?.ToString() ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.AdminRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        services.AddProblemDetails();
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        });
        services.AddOpenApi();
        services.AddHealthChecks()
            .AddDbContextCheck<TollgateDbContext>("database", tags: ["ready"])
            .AddCheck<PolicyCacheHealthCheck>("policy-cache", tags: ["ready"])
            .AddCheck<LedgerHealthCheck>("ledger", tags: ["ready"])
            .AddCheck<GuardrailModelsHealthCheck>("guardrail-models", tags: ["ready"]);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = limits.MaxBodyBytes);

        // traces and metrics only when a collector is configured (PRD section 19, observability)
        if (!string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            services.AddOpenTelemetry()
                .WithTracing(t => t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddOtlpExporter())
                .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddOtlpExporter());
        }
    }

    public static void MapTollgate(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        var console = ConsoleHosting.Files(app);
        app.UseConsoleFiles(console);
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();

        app.MapOpenApi().AllowAnonymous();
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();

        var admin = app.MapGroup("/admin/v1");
        admin.MapAuth();
        var managed = admin.MapGroup("").RequireRateLimiting(AdminLimiter);
        managed.MapTeams();
        managed.MapApplications();
        managed.MapKeys();
        managed.MapBudgets();
        managed.MapUsage();
        managed.MapPolicies();
        managed.MapGuardrailEvents();
        managed.MapRequests();
        managed.MapAudit();
        managed.MapOverview();
        managed.MapUsers();

        app.MapProxy();
        app.MapConsoleFallback(console);
    }

    /// <summary>
    /// The maintenance step of the delivery pipeline, run with the owner role before the gateway takes traffic: migrations,
    /// ledger partitions, privileges of the application role, and the demonstration seed. With <paramref name="reset"/>,
    /// the nightly reset of the demonstration: the data is deleted first, so the seed runs again. It refuses to run unless
    /// the demonstration is enabled, so it can never empty a database that holds real data by mistake. Returns the exit code.
    /// </summary>
    public static async Task<int> RunMaintenanceAsync(this IServiceProvider root, bool reset = false, CancellationToken ct = default)
    {
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var demo = sp.GetRequiredService<IOptions<DemoOptions>>().Value;
        if (reset && !demo.Enabled)
        {
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Tollgate.Startup")
                .LogError("reset-demo deletes all data and runs only with Demo:Enabled set; nothing was changed");
            return 2;
        }
        var maintenance = sp.GetRequiredService<DatabaseMaintenance>();
        await maintenance.MigrateAsync(ct);
        await maintenance.EnsureLedgerPartitionsAsync(sp.GetRequiredService<TimeProvider>().GetUtcNow(), ct: ct);
        await maintenance.GrantApplicationRoleAsync(sp.GetRequiredService<IOptions<DatabaseOptions>>().Value.AppRole, ct);
        if (reset) await maintenance.ResetDemonstrationDataAsync(ct);
        if (demo.Enabled)
        {
            var hasher = sp.GetRequiredService<IPasswordHasher<User>>();
            await sp.GetRequiredService<DemoSeeder>().SeedAsync(p => hasher.HashPassword(null!, p), demo.UserPassword, ct, demo.History);
        }
        return 0;
    }

    /// <summary>
    /// "invite-admin": the way in for a new installation, where nobody can sign in yet. Queues an invitation for an administrator,
    /// which the running gateway sends. Refused while any active administrator exists: from then on, administrators invite
    /// users in the console. Run with the owner connection (as the maintenance step), after the migrations.
    /// </summary>
    public static async Task<int> InviteFirstAdministratorAsync(this IServiceProvider root, string email, string name, CancellationToken ct = default)
    {
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Tollgate.Startup");
        var db = sp.GetRequiredService<TollgateDbContext>();
        email = AuthEndpoints.NormaliseEmail(email);
        name = name.Trim();
        if (!AuthEndpoints.IsValidEmail(email) || name.Length is 0 or > 120)
        {
            log.LogError("Give a valid email address and a display name of 1 to 120 characters");
            return 2;
        }
        if (await db.Users.AnyAsync(u => u.Role == UserRole.Administrator && u.EmailVerifiedAt != null && u.DisabledAt == null && !u.IsDemo, ct))
        {
            log.LogError("An active administrator exists; invite users in the console (Users screen). Nothing was changed");
            return 3;
        }
        var now = sp.GetRequiredService<TimeProvider>().GetUtcNow();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == email, ct);
        if (user is not null && user.Status != UserStatus.Invited)
        {
            log.LogError("{Email} already has an account; nothing was changed", Core.Auth.SignInPolicy.MaskEmail(email));
            return 3;
        }
        if (user is null)
        {
            user = new User { Email = email, DisplayName = name, Role = UserRole.Administrator, CreatedAt = now };
            db.Users.Add(user);
        }
        db.EmailOutbox.Add(new EmailMessage { UserId = user.Id, Kind = EmailKind.Invitation, CreatedAt = now, NextAttemptAt = now });
        sp.GetRequiredService<AuditTrail>().Record(db, AuditActions.UserInvited, "user", user.Id, user.Email, actorLabel: "invite-admin",
            after: new { user.Email, name = user.DisplayName, role = user.Role });
        await db.SaveChangesAsync(ct);
        log.LogInformation("Invitation for {Email} queued; the running gateway sends it within seconds", Core.Auth.SignInPolicy.MaskEmail(email));
        return 0;
    }

    /// <summary>
    /// "healthcheck": the container health probe. The runtime image has no curl or wget, so the gateway probes itself.
    /// </summary>
    public static async Task<int> ProbeAsync(string path)
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0] ?? "8080";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{port}{path}");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}

/// <summary>
/// Ready only once the policy cache and the budget totals have loaded: before that every key would be looked up in the
/// database, and requests under a hard budget are refused.
/// </summary>
internal sealed class PolicyCacheHealthCheck(PolicyCache cache, BudgetTracker budgets) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(!cache.IsLoaded ? HealthCheckResult.Unhealthy("The policy cache has not loaded.")
            : !budgets.IsLoaded ? HealthCheckResult.Unhealthy("The budget totals have not been rebuilt from the ledger.")
            : HealthCheckResult.Healthy($"{cache.Current.KeyCount} keys, loaded {cache.Current.LoadedAt:O}"));
}

/// <summary>
/// Not ready until the configured guardrail models have loaded and answered a test input (PRD section 14). A model that is
/// not configured or failed to load leaves the gateway degraded but serving: its guardrail fails, and the failure setting
/// of each policy decides whether such requests are forwarded or refused.
/// </summary>
internal sealed class GuardrailModelsHealthCheck(GuardrailModelLoader loader, IInjectionScorer scorer, INameDetector names) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (!loader.Done) return Task.FromResult(HealthCheckResult.Unhealthy("The guardrail models are loading."));
        var missing = new List<string>();
        if (!scorer.IsReady) missing.Add("injection classifier");
        if (!names.IsReady) missing.Add("name detector");
        return Task.FromResult(missing.Count > 0
            ? HealthCheckResult.Degraded($"Not loaded: {string.Join(", ", missing)}. Those checks fail and the failure setting of each policy applies.")
            : HealthCheckResult.Healthy($"{scorer.Describe}; {names.Describe}"));
    }
}

/// <summary>Degraded while rows wait in the ledger buffer beyond a tenth of its size; unhealthy when it is full (NFR-06).</summary>
internal sealed class LedgerHealthCheck(LedgerWriter ledger, IOptions<LedgerOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var depth = ledger.Depth;
        var size = options.Value.BufferSize;
        return Task.FromResult(ledger.IsFull ? HealthCheckResult.Unhealthy($"The ledger buffer is full ({depth} rows)")
            : depth > size / 10 ? HealthCheckResult.Degraded($"{depth} of {size} ledger rows waiting")
            : HealthCheckResult.Healthy($"{depth} waiting, {ledger.Written} written"));
    }
}
