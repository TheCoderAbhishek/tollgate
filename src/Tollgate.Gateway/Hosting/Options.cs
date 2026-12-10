namespace Tollgate.Gateway.Hosting;

/// <summary>Configuration of PRD section 19. Budgets, policies, routes and prices are data, not configuration.</summary>
public sealed class DatabaseOptions
{
    public const string Section = "Database";
    /// <summary>The role the gateway connects as. The maintenance step grants it read and append-only rights.</summary>
    public string AppRole { get; set; } = "tollgate_app";
    /// <summary>Development convenience: apply migrations and seed at start-up with the gateway's own connection.</summary>
    public bool MigrateOnStart { get; set; }
}

public sealed class DemoOptions
{
    public const string Section = "Demo";
    /// <summary>Seed data, role picker on the sign-in screen, the traffic generator and the nightly reset (reset-demo).</summary>
    public bool Enabled { get; set; }
    /// <summary>Optional password for the demonstration users. Without it they can use the role picker only.</summary>
    public string? UserPassword { get; set; }
    /// <summary>Also seed synthetic traffic for the month to date, so the console has data on first start.</summary>
    public bool History { get; set; }
    /// <summary>Live traffic while the gateway runs.</summary>
    public DemoTrafficOptions Traffic { get; set; } = new();
}

public sealed class DemoTrafficOptions
{
    /// <summary>Model calls a minute the gateway makes to itself, spread over the applications. 0: off.</summary>
    public int RequestsPerMinute { get; set; }
    /// <summary>Address of the gateway's own proxy API. Empty: the first address it listens on.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class LimitsOptions
{
    public const string Section = "Limits";
    public long MaxBodyBytes { get; set; } = 1_048_576;
    /// <summary>Per user, on the admin API (PRD section 14, conventions).</summary>
    public int AdminRequestsPerMinute { get; set; } = 60;
    /// <summary>Per client address, on sign-in.</summary>
    public int SignInAttemptsPerMinute { get; set; } = 5;
    /// <summary>Per client address, on invitation acceptance, password reset and their codes.</summary>
    public int AccountActionsPerMinute { get; set; } = 10;
    /// <summary>Per client address, on session refresh and sign-out.</summary>
    public int SessionRequestsPerMinute { get; set; } = 120;
    /// <summary>Per client address, on the proxy: requests with an invalid key before the address is refused for the minute.</summary>
    public int FailedAuthPerMinute { get; set; } = 60;
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    public const string Issuer = "tollgate";
    public const string Audience = "tollgate-console";
    /// <summary>At least 32 bytes. Required outside Development and the demonstration; held in a secret store.</summary>
    public string? SigningKey { get; set; }
    /// <summary>Of an access token. The session behind it lasts longer (Session section) and renews it.</summary>
    public int LifetimeMinutes { get; set; } = 15;
}
