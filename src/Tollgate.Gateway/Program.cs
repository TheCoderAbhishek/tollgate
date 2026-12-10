using Microsoft.Extensions.Options;
using Tollgate.Gateway.Hosting;

// tollgate                 serve the proxy API, the admin API and (from Day 5) the console
// tollgate migrate         maintenance step with the owner role: migrations, partitions, privileges, demonstration seed
// tollgate reset-demo      the nightly reset of a demonstration database: maintenance, data deleted, seeded again
// tollgate healthcheck     container health probe (exit code 0 when ready)
// tollgate invite-admin <email> <name>
//                          bootstrap: invite the first administrator (refused while an active administrator exists);
//                          the running gateway sends the invitation email
var command = args.FirstOrDefault();
if (command == "healthcheck") return await TollgateHost.ProbeAsync("/health/ready");

var builder = WebApplication.CreateBuilder(command == "invite-admin" ? [] : args);
builder.AddTollgateSecrets();
var maintenanceOnly = command is "migrate" or "reset-demo" or "invite-admin";
builder.AddTollgate(maintenanceOnly);
var app = builder.Build();

if (command == "invite-admin")
{
    if (args.Length != 3)
    {
        Console.Error.WriteLine("Usage: tollgate invite-admin <email> \"<display name>\"");
        return 2;
    }
    return await app.Services.InviteFirstAdministratorAsync(args[1], args[2]);
}
if (maintenanceOnly)
{
    return await app.Services.RunMaintenanceAsync(reset: command == "reset-demo");
}
if (app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value.MigrateOnStart)
    await app.Services.RunMaintenanceAsync();

app.MapTollgate();
await app.RunAsync();
return 0;

namespace Tollgate.Gateway
{
    /// <summary>Entry-point marker for WebApplicationFactory in the tests.</summary>
    public sealed class GatewayMarker;
}
