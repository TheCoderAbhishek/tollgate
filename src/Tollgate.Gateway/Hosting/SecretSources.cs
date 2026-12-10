using Azure.Core;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace Tollgate.Gateway.Hosting;

/// <summary>
/// Where secrets come from (D-61). No secret is ever in appsettings or the repository:
/// <list type="bullet">
/// <item>Development: .NET User Secrets (dotnet user-secrets), loaded by the host in the Development environment. A container
/// started from compose.secrets.yaml mounts the same file and sets UserSecrets:Enabled.</item>
/// <item>Production: Azure Key Vault, read at start-up with the container's managed identity (KeyVault:Uri, KeyVault:ClientId).
/// Only secrets named "{prefix}--Section--Key" are loaded, so the gateway and the maintenance job can share one vault and
/// still receive different values (gateway--ConnectionStrings--Default is the restricted role, jobs--… the owner).</item>
/// </list>
/// </summary>
public static class SecretSources
{
    public static void AddTollgateSecrets(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var vault = config["KeyVault:Uri"];

        if (config.GetValue<bool>("UserSecrets:Enabled") && !builder.Environment.IsDevelopment())
        {
            if (!string.IsNullOrWhiteSpace(vault))
                throw new InvalidOperationException("UserSecrets:Enabled is for local containers and cannot be combined with KeyVault:Uri.");
            // before the environment variables, as in Development, so an explicit variable still wins
            var at = config.Sources.ToList().FindIndex(s => s is EnvironmentVariablesConfigurationSource);
            var secrets = new ConfigurationBuilder().AddUserSecrets<GatewayMarker>(optional: true).Sources.Single();
            config.Sources.Insert(at < 0 ? config.Sources.Count : at, secrets);
        }

        if (!string.IsNullOrWhiteSpace(vault))
        {
            if (!Uri.TryCreate(vault, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                throw new InvalidOperationException("KeyVault:Uri must be the vault's https address, such as https://tollgate-kv.vault.azure.net/.");
            var clientId = config["KeyVault:ClientId"];
            // in Azure the container's user-assigned identity; elsewhere (an operator testing against a vault) az login and the like
            TokenCredential credential = string.IsNullOrWhiteSpace(clientId)
                ? new DefaultAzureCredential(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true })
                : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
            config.AddAzureKeyVault(new SecretClient(uri, credential), new AzureKeyVaultConfigurationOptions
            {
                Manager = new PrefixedSecretManager(config["KeyVault:Prefix"] ?? PrefixedSecretManager.Gateway),
                ReloadInterval = TimeSpan.FromMinutes(30),
            });
        }
    }
}

/// <summary>Loads only "{prefix}--A--B" secrets and maps them to the configuration key "A:B".</summary>
public sealed class PrefixedSecretManager(string prefix) : KeyVaultSecretManager
{
    public const string Gateway = "gateway";
    public const string Jobs = "jobs";
    private readonly string _start = prefix + "--";

    public override bool Load(SecretProperties secret) =>
        secret.Name.StartsWith(_start, StringComparison.OrdinalIgnoreCase) && secret.Enabled != false;

    public override string GetKey(KeyVaultSecret secret) => secret.Name[_start.Length..].Replace("--", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
}
