using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Tollgate.Core.Model;

namespace Tollgate.Infrastructure.Data;

/// <summary>
/// Tables of PRD section 13, named in snake_case. Allowed values are enforced by check constraints, money is numeric,
/// and nothing cascades: rows that the ledger or the audit trail refer to cannot disappear underneath them.
/// </summary>
public sealed class TollgateDbContext(DbContextOptions<TollgateDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<Application> Applications => Set<Application>();
    public DbSet<VirtualKey> VirtualKeys => Set<VirtualKey>();
    public DbSet<Policy> Policies => Set<Policy>();
    public DbSet<Budget> Budgets => Set<Budget>();
    public DbSet<Provider> Providers => Set<Provider>();
    public DbSet<ModelRoute> ModelRoutes => Set<ModelRoute>();
    public DbSet<ModelPrice> ModelPrices => Set<ModelPrice>();
    public DbSet<RequestRecord> Requests => Set<RequestRecord>();
    public DbSet<GuardrailEvent> GuardrailEvents => Set<GuardrailEvent>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<BenchmarkRun> BenchmarkRuns => Set<BenchmarkRun>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<UserToken> UserTokens => Set<UserToken>();
    public DbSet<EmailMessage> EmailOutbox => Set<EmailMessage>();

    /// <summary>Tables the application role may only read and append to (PRD section 13, constraints).</summary>
    public static readonly IReadOnlySet<string> AppendOnlyTables = new HashSet<string> { "requests", "guardrail_events", "audit_events", "benchmark_runs" };

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.DisplayName).HasMaxLength(120);
            e.Property(x => x.Role).HasConversion(Lower<UserRole>()).HasMaxLength(20);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_users_role", In("role", Enum.GetNames<UserRole>().Select(n => n.ToLowerInvariant())));
                // an account that proved its address has a password: activation sets both in one transaction
                t.HasCheckConstraint("ck_users_verified_has_password", "email_verified_at IS NULL OR password_hash IS NOT NULL");
            });
            e.Ignore(x => x.Status);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.InvitedById).OnDelete(DeleteBehavior.SetNull);
        });

        // Sign-in state of an account. These rows belong to the account alone, so they go with it: the one exception to
        // "nothing cascades" (an invitation that is cancelled before it is accepted deletes the account).
        b.Entity<UserSession>(e =>
        {
            e.ToTable("user_sessions");
            e.HasIndex(x => x.RefreshHash).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.RefreshHash).HasMaxLength(64);
            e.Property(x => x.PreviousHash).HasMaxLength(64);
            e.Property(x => x.RevokedReason).HasMaxLength(40);
            e.Property(x => x.Method).HasMaxLength(20);
            e.Property(x => x.IpAddress).HasMaxLength(45);
            e.Property(x => x.UserAgent).HasMaxLength(300);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UserToken>(e =>
        {
            e.ToTable("user_tokens");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Purpose });
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.Property(x => x.Purpose).HasConversion(Lower<TokenPurpose>()).HasMaxLength(20);
            e.ToTable(t => t.HasCheckConstraint("ck_user_tokens_purpose", In("purpose", Enum.GetNames<TokenPurpose>().Select(n => n.ToLowerInvariant()))));
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EmailMessage>(e =>
        {
            e.ToTable("email_outbox");
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Kind).HasConversion(Lower<EmailKind>()).HasMaxLength(20);
            e.Property(x => x.Status).HasConversion(Lower<EmailStatus>()).HasMaxLength(20);
            e.Property(x => x.LastError).HasMaxLength(300);
            e.Property(x => x.ProviderMessageId).HasMaxLength(200);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_email_outbox_kind", In("kind", Enum.GetNames<EmailKind>().Select(n => n.ToLowerInvariant())));
                t.HasCheckConstraint("ck_email_outbox_status", In("status", Enum.GetNames<EmailStatus>().Select(n => n.ToLowerInvariant())));
            });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Team>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.CostCentre).HasMaxLength(40);
        });

        b.Entity<Application>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(63);
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasOne(x => x.Team).WithMany(t => t.Applications).HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Policy).WithMany().HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<VirtualKey>(e =>
        {
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.Property(x => x.KeyHash).HasColumnType("character(64)");
            e.Property(x => x.KeyPrefix).HasMaxLength(12);
            e.Property(x => x.Name).HasMaxLength(80);
            e.HasOne(x => x.Application).WithMany(a => a.Keys).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Policy>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(63);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.RequestsPerMinute).HasColumnName("rpm_limit");
            e.Property(x => x.TokensPerMinute).HasColumnName("tpm_limit");
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.Guardrails).HasColumnType("jsonb").HasConversion(JsonConverter<GuardrailSettings>(), JsonComparer<GuardrailSettings>());
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_policies_limits", "rpm_limit > 0 AND tpm_limit > 0 AND max_concurrent > 0 AND max_output_tokens > 0");
            });
        });

        b.Entity<Budget>(e =>
        {
            e.Property(x => x.LimitUsd).HasPrecision(12, 2);
            e.Property(x => x.Mode).HasConversion(Lower<BudgetMode>()).HasMaxLength(8);
            e.HasIndex(x => x.TeamId).IsUnique().HasFilter("team_id IS NOT NULL");
            e.HasIndex(x => x.ApplicationId).IsUnique().HasFilter("application_id IS NOT NULL");
            e.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Application>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_budgets_scope", "(team_id IS NULL) <> (application_id IS NULL)");
                t.HasCheckConstraint("ck_budgets_mode", In("mode", ["hard", "soft"]));
                t.HasCheckConstraint("ck_budgets_limit", "limit_usd >= 0");
                t.HasCheckConstraint("ck_budgets_warn", "warn_at_pct BETWEEN 1 AND 100");
            });
        });

        b.Entity<Provider>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(40);
            e.Property(x => x.SecretRef).HasMaxLength(200);
        });

        b.Entity<ModelRoute>(e =>
        {
            e.HasIndex(x => new { x.Alias, x.Position }).IsUnique();
            e.Property(x => x.Alias).HasMaxLength(63);
            e.Property(x => x.Model).HasMaxLength(120);
            e.HasOne(x => x.Provider).WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_model_routes_position", "position >= 0"));
        });

        b.Entity<ModelPrice>(e =>
        {
            e.HasIndex(x => new { x.ProviderId, x.Model, x.EffectiveFrom }).IsUnique();
            e.Property(x => x.Model).HasMaxLength(120);
            e.Property(x => x.InputPerMTok).HasPrecision(12, 6).HasColumnName("input_per_mtok");
            e.Property(x => x.OutputPerMTok).HasPrecision(12, 6).HasColumnName("output_per_mtok");
            e.HasOne(x => x.Provider).WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_model_prices_positive", "input_per_mtok >= 0 AND output_per_mtok >= 0"));
        });

        // The ledger is partitioned by month. EF cannot declare partitioning, so the table is created by SQL in the initial
        // migration and EF only maps it.
        b.Entity<RequestRecord>(e =>
        {
            e.ToTable("requests", t => t.ExcludeFromMigrations());
            e.HasKey(x => new { x.Id, x.CreatedAt });
            e.Property(x => x.CostUsd).HasPrecision(14, 6);
            e.Property(x => x.PromptHash).HasColumnType("character(64)");
            e.Property(x => x.Excerpt).HasMaxLength(200);
            e.Property(x => x.Attempts).HasColumnType("jsonb");
        });

        b.Entity<GuardrailEvent>(e =>
        {
            e.Property(x => x.Score).HasPrecision(4, 3);
            e.Property(x => x.Threshold).HasPrecision(4, 3);
            e.Property(x => x.Details).HasColumnType("jsonb");
            e.HasIndex(x => new { x.ApplicationId, x.CreatedAt });
            e.HasIndex(x => x.RequestId);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_guardrail_events_guardrail", In("guardrail", GuardrailNames.All));
                t.HasCheckConstraint("ck_guardrail_events_action", In("action", GuardrailNames.Actions));
                t.HasCheckConstraint("ck_guardrail_events_mode", In("mode", GuardrailNames.Modes));
            });
        });

        b.Entity<AuditEvent>(e =>
        {
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.TargetType, x.TargetId });
            e.Property(x => x.ActorLabel).HasMaxLength(254);
            e.Property(x => x.ActorRole).HasMaxLength(20);
            e.Property(x => x.Action).HasMaxLength(60);
            e.Property(x => x.TargetType).HasMaxLength(40);
            e.Property(x => x.TargetLabel).HasMaxLength(200);
            e.Property(x => x.Before).HasColumnType("jsonb");
            e.Property(x => x.After).HasColumnType("jsonb");
            e.Property(x => x.Reason).HasMaxLength(500);
            e.Property(x => x.SourceIp).HasMaxLength(45);
            e.Property(x => x.UserAgent).HasMaxLength(300);
        });

        b.Entity<BenchmarkRun>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Commit).HasMaxLength(40);
            e.Property(x => x.Metrics).HasColumnType("jsonb");
            e.ToTable(t => t.HasCheckConstraint("ck_benchmark_runs_kind", In("kind", ["benchmark", "load"])));
        });
    }

    private static string In(string column, IEnumerable<string> values) => $"{column} IN ({string.Join(", ", values.Select(v => $"'{v}'"))})";

    private static ValueConverter<T, string> Lower<T>() where T : struct, Enum =>
        new(v => v.ToString().ToLowerInvariant(), s => Enum.Parse<T>(s, true));

    private static ValueConverter<T, string> JsonConverter<T>() where T : class =>
        new(v => JsonSerializer.Serialize(v, Json), s => JsonSerializer.Deserialize<T>(s, Json)!);

    private static ValueComparer<T> JsonComparer<T>() where T : class =>
        new((a, c) => JsonSerializer.Serialize(a, Json) == JsonSerializer.Serialize(c, Json),
            v => JsonSerializer.Serialize(v, Json).GetHashCode(StringComparison.Ordinal),
            v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, Json), Json)!);
}

/// <summary>Lets the dotnet-ef tool build the context without starting the gateway.</summary>
public sealed class DesignTimeFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<TollgateDbContext>
{
    public TollgateDbContext CreateDbContext(string[] args)
    {
        var b = new DbContextOptionsBuilder<TollgateDbContext>();
        b.UseTollgate("Host=localhost;Database=tollgate_design");
        return new TollgateDbContext(b.Options);
    }
}

public static class DbContextOptionsExtensions
{
    public static DbContextOptionsBuilder UseTollgate(this DbContextOptionsBuilder b, string connectionString) =>
        b.UseNpgsql(connectionString, o => o.MigrationsHistoryTable("__ef_migrations_history")).UseSnakeCaseNamingConvention();
}
