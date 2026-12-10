# Deployment

The demonstration environment of PRD section 19: one public address that serves the console, the admin API and the
proxy, with the simulated provider behind it. It is built for a free or nearly free monthly cost, and it can be
removed by deleting one resource group.

| Element | Where | Notes |
|---|---|---|
| Gateway | Azure Container Apps, consumption plan | One container: proxy, admin API and console, with the guardrail models inside the image. At most one replica (budgets and limits are exact on one instance only, NFR-21), none when idle. |
| Simulated provider | Azure Container Apps, same environment | Internal address only. |
| Maintenance step | Container Apps job, started by the pipeline | `migrate`: migrations, ledger partitions, privileges of `tollgate_app`, demonstration seed. Runs before the gateway gets a new image. |
| Nightly reset | Container Apps job, 03:00 UTC | `reset-demo`: the maintenance step, then all demonstration data deleted and seeded again. Refuses to run unless `Demo:Enabled` is set. |
| Database | Neon PostgreSQL, free plan | Outside Azure. TLS required. |
| Images | GitHub Container Registry | Tagged with the commit. Rolling back is redeploying an earlier tag. |
| Logs | Log Analytics | Capped at 0.1 GB a day, inside the free monthly allowance. |

`infra/main.bicep` describes the Azure part; `.github/workflows/deploy.yml` builds, deploys and checks it.

## Sizing: read this first

The PRD planned one processor. The load test ([load-test.md](load-test.md)) shows that the injection classifier
cannot answer within its 150 ms limit on one processor, not even for a short prompt. It then fails open and every
request records a guardrail failure: the demonstration would never block an attack. The template therefore defaults to
2 processors and 4 GiB (`GATEWAY_CPU`, `GATEWAY_MEMORY`). Choose with the cost table below.

| Gateway size | Free while active, per month | Worst case if kept busy all month |
|---|---|---|
| 1 vCPU, 2 GiB | about 50 hours | about US$75 |
| 2 vCPU, 4 GiB | about 25 hours | about US$150 |

The free grant of Container Apps is 180,000 vCPU-seconds and 360,000 GiB-seconds a month. The gateway scales to zero
when no one uses it, so an idle month costs nothing. A public address can be kept busy by anyone, though. Set a budget
alert on the resource group (Cost Management, Budgets) and keep the maximum of one replica. Prices are list prices of
December 2026; check the pricing page for your region.

## One-time setup

### 1. Neon

1. Create a project and a database named `tollgate`, in the region closest to the Azure region you will use.
2. Under Roles, add a role named `tollgate_app`. Copy its password once.
3. Build two connection strings in the Npgsql format, both to the direct (not pooled) endpoint. The gateway has one
   replica and a small pool, so it does not need the pooler:

   ```
   Host=<endpoint>.neon.tech;Database=tollgate;Username=<owner role>;Password=<...>;SSL Mode=VerifyFull;Maximum Pool Size=10
   Host=<endpoint>.neon.tech;Database=tollgate;Username=tollgate_app;Password=<...>;SSL Mode=VerifyFull;Maximum Pool Size=20
   ```

   The first is for the jobs, which run as the owner. The second is for the gateway, which may only append to the
   ledger and the audit trail.

### 2. Azure

Create a resource group and an identity that GitHub Actions can sign in as, without a stored password (OpenID Connect):

```powershell
az group create -n tollgate-demo -l westeurope
az ad app create --display-name tollgate-deploy
az ad sp create --id <appId>
az role assignment create --assignee <appId> --role Contributor --scope /subscriptions/<subscriptionId>/resourceGroups/tollgate-demo
az ad app federated-credential create --id <appId> --parameters '{\"name\":\"github-demo\",\"issuer\":\"https://token.actions.githubusercontent.com\",\"subject\":\"repo:<owner>/<repo>:environment:demo\",\"audiences\":[\"api://AzureADTokenExchange\"]}'
```

The Container Apps resource provider must be registered once per subscription: `az provider register -n Microsoft.App`
and `az provider register -n Microsoft.OperationalInsights`.

### 3. GitHub

Create an environment named `demo` (Settings, Environments) and add:

| Kind | Name | Value |
|---|---|---|
| Secret | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | From step 2. |
| Secret | `DB_OWNER_CONNECTION_STRING`, `DB_APP_CONNECTION_STRING` | From step 1. |
| Secret | `JWT_SIGNING_KEY` | 32 random bytes or more, for example `[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))`. |
| Secret | `PROVIDER_KEY` | Any random string; the gateway's credential for the simulated provider. |
| Secret (optional) | `SMTP_PASSWORD` | The relay password, for example a Gmail app password. Without `SMTP_HOST` no email is sent (see below). |
| Variable (optional) | `SMTP_HOST`, `SMTP_PORT`, `SMTP_USERNAME`, `EMAIL_FROM_ADDRESS` | The relay for invitations and password resets: `smtp.gmail.com`, `587`, the Gmail address, and the same address (Gmail sends only as the login). |
| Secret (optional) | `GHCR_READ_TOKEN` | A token with `read:packages`, only if the images stay private. |
| Variable | `DEPLOY_ENABLED` | `true`. Put it on the repository, not the environment: the pipeline reads it before it enters the environment. |
| Variable | `AZURE_RESOURCE_GROUP` | `tollgate-demo`. Also a repository variable. |
| Variable (optional) | `GATEWAY_CPU`, `GATEWAY_MEMORY` | `2.0` and `4Gi` by default. |
| Variable (optional) | `CLASSIFIER` | `model.onnx` (fp32, the benchmark's choice) or `model.int8.onnx` (about twice as fast, 1.7% false positives at 0.80). |

The first run pushes the images as private packages. Either make `tollgate-gateway` and `tollgate-fakeprovider`
public (package settings), or set `GHCR_READ_TOKEN`.

### 4. Secrets live in Azure Key Vault

The deployment creates a Key Vault (role-based access, purge protection) and a user-assigned managed identity with only
"Key Vault Secrets User" on it. The workflow writes the GitHub secrets above into the vault; no container holds a
secret, and the gateway and the jobs read the vault at start-up with the identity (D-61). Each process reads only the
secrets with its prefix:

| Secret in the vault | Read by |
|---|---|
| `gateway--ConnectionStrings--Default` | gateway (the restricted role) |
| `gateway--Jwt--SigningKey` | gateway |
| `gateway--Providers--simulated--ApiKey` | gateway, and the simulated provider through a Key Vault reference |
| `gateway--Email--Smtp--Password` | gateway |
| `jobs--ConnectionStrings--Default` | maintenance and reset jobs (the owner) |

To rotate a secret, set a new version (`az keyvault secret set --vault-name <keyVaultName> -n <name> --value ...`,
the vault name is a deployment output) and restart the revision; or change the GitHub secret and deploy. A deployment
with an empty secret leaves the vault's current value alone. The vault is soft-deleted with the resource group and
kept 90 days; deploying again into a new group needs a different name, or the old vault purged.

To give yourself access for troubleshooting, assign "Key Vault Secrets Officer" on the vault to your account, and
remove it afterwards.

### 5. The first administrator

Console accounts are by invitation (D-60). After the first deployment, invite the first administrator with the
maintenance job's image:

```powershell
$image = az containerapp job show -g tollgate-demo -n tollgate-migrate --query "properties.template.containers[0].image" -o tsv
az containerapp job start -g tollgate-demo -n tollgate-migrate --image $image --args "invite-admin" "you@example.com" "Your Name"
```

The gateway sends the invitation within seconds (it needs `SMTP_HOST`); the link and code work for 24 hours. The
command is refused once an administrator has activated an account. The demonstration users and their role picker stay available
as long as `Demo:Enabled` is on.

## A deployment

A push to `main` runs CI. When CI is green, `deploy` runs:

1. Builds the gateway image with the models (target `release`) and the simulated provider image, and pushes both,
   tagged with the commit.
2. Deploys `infra/main.bicep`. The jobs get the new image; the gateway keeps its current one.
3. Starts the maintenance job and waits for it. Migrations must stay compatible with the version still running.
4. Moves the gateway to the new image, and waits until `/health/ready` answers (from zero, loading the models takes
   about a minute).
5. Runs the smoke test against the public address. The smoke test revokes the key it creates.
6. Runs the scripted demonstration (`console/e2e/demo.spec.ts`) against the public address. It puts back the budget
   and policy it changes; the nightly reset clears the keys it creates.

To roll back, run `deploy` by hand (Actions, deploy, Run workflow) with the commit hash of an earlier image. That skips
the build and the maintenance job.

## Operations

| Situation | How it shows | What to do |
|---|---|---|
| A deployment fails | The workflow stops at readiness, smoke or demonstration. | The previous revision keeps serving only if the update failed; otherwise redeploy the previous image tag. |
| The database is unreachable | Readiness fails; the log names the database. | Neon suspends idle computes; the first connection wakes them. Check the Neon status page and the connection strings. |
| Invitations or reset emails do not arrive | The Users screen shows the invitation as not delivered; the audit trail has `email.failed`. | Check the gateway log for the SMTP answer. With Gmail: the app password must belong to `SMTP_USERNAME`, two-step verification must be on, and the sender must be the same address. The gateway retries six times over about an hour; "Send again" starts over. |
| The demonstration data looks wrong | Odd budgets or keys after a long demonstration. | Run the reset job by hand: `az containerapp job start -g tollgate-demo -n tollgate-reset`. |
| Costs rise | A budget alert. | Take the public address away: `az containerapp ingress disable -g tollgate-demo -n tollgate-gateway`. The gateway then scales to zero. `ingress enable` brings it back. |
| Everything should go | | `az group delete -n tollgate-demo`, and delete the Neon project. |

The application runbook (provider down, budget spent, classifier slow, ledger buffer full, leaked key, false alarms)
is in the PRD, section 19.5, and in the README.
