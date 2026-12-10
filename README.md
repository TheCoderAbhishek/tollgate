# Tollgate

A .NET AI gateway for chat completions, with per-team budgets, rate limits, guardrails and an audit trail. Applications call
Tollgate with a virtual key instead of a provider key; Tollgate checks the key, policy and budget, applies the guardrails,
routes the call to a provider and records the cost.

The specification is the Tollgate PRD (`D:\mini projects\PRDs\Tollgate-PRD.docx`, version 1.0). Requirement ids such as
FR-KY-02 in the code and tests refer to it.

## Status: Day 6 of 6, built; not yet public

Added after Day 6: console accounts (D-60, D-61)

- Invite-only accounts: an administrator invites an address with a role on the new Users screen; the invitee proves the
  address with an emailed link or six-digit code and chooses a password. Password reset the same way. Administrators
  change roles and disable accounts; each of those, and a reset, signs the user out everywhere at once.
- Sessions: a 15-minute access token kept only in the page's memory, renewed from an HttpOnly cookie whose refresh token
  rotates on every use; reuse of an old one ends the session. Sessions end after 2 hours unused or 12 hours in all.
- Email through SMTP (MailKit, TLS required) from an outbox with retries; locally the stack writes .eml files to
  `artifacts/mail`. Secrets come from User Secrets in development and from Azure Key Vault, read with a managed
  identity, in production; no container holds a secret any more.

Done on Day 6:

- The load test of PRD section 18.5 (`tools/Tollgate.LoadTest`), measured with the gateway on one processor at 100
  requests a second for 5 minutes: 0 errors in every run; added latency p50 / p95 5.8 / 9.4 ms without guardrails and
  6.3 / 9.9 ms with the pattern guardrails; with the injection classifier one processor is saturated (p95 526 ms) and
  every request goes through unchecked. Results and what they mean: [docs/load-test.md](docs/load-test.md). CI runs a
  short version and gates the pattern guardrails at p95 30 ms.
- Model inference on threads of its own, which took p95 at low load from 3.4 s to under 0.4 s on one processor (D-49).
- The deployment to Azure Container Apps with Neon PostgreSQL: `infra/main.bicep`, `.github/workflows/deploy.yml`
  (images with the models to GitHub's registry, maintenance job before the new version, smoke test and the scripted
  demonstration against the public address, rollback by image tag) and [docs/deployment.md](docs/deployment.md),
  with the costs and the one-time setup. The template asks for 2 processors, because the classifier does not fit one
  (D-50).
- `tollgate reset-demo`, the nightly reset of the demonstration data, and a traffic generator that sends the gateway a
  few live requests a minute through its own proxy API (D-53, D-54).
- A key the policy cache has not seen is found in the database again (D-56); the smoke test revokes its own key.
- The scripted demonstration can play captioned and slowly, for the demonstration video (docs/demo.md, D-57).
- The console works on tablets and phones as well as on the desktop (D-58); fixes from an end-to-end test pass (D-59).

Not done yet, because each needs the owner's accounts and approval: the public repository, the Azure and Neon
resources, the first deployment (and so the public address), and the recorded video.

Done on Day 5:

- The console, served by the gateway at http://localhost:8090 (React, TypeScript, Tailwind; a strict content security
  policy, no third-party scripts). Sign-in with a password or as a demonstration role; the session lasts 60 minutes and
  an expired one returns to the same screen after sign-in. What each role sees follows the admin API's capabilities.
- Screens: overview (spend against team budgets, requests, redactions and blocks, refusals for budget, by team), keys and
  budgets (status filters, create a key shown once, rotate, revoke, set a budget), request log and request view (stage
  timeline, routing attempts, guardrail findings, price in force, cost and budget left, the redacted excerpt), guardrail
  events, the policy editor (with a review of changes that shows how many recent requests a block would have refused),
  audit (before and after values), and the benchmark report.
- Admin API: `GET /admin/v1/requests` and `/requests/{id}`, `GET /audit`, `GET /overview` and
  `GET /applications/summary`. The ledger also records the time of admission and guard, and every routing attempt.
- A month of synthetic history at the first start of the demonstration stack, so every screen has data (D-41).
- [docs/demo.md](docs/demo.md), the scripted demonstration, also run by Playwright in CI (`console/e2e/demo.spec.ts`).

Done on Day 4:

- Guardrails on every request, per policy, each `off`, `shadow` (record only) or `enforce`, with a failure setting
  (`closed`: 503 `guardrail_unavailable`; `open`: forward and record):
  - Credentials (keys, tokens, private keys, passwords in assignments and URLs, random-looking tokens) are replaced by
    `<SECRET_n>` or, if the policy says so, the request is refused with 400 `guardrail_blocked`. Never restored.
  - Personal data by pattern with checksums (e-mail, phone, IBAN, card, IP) and person names by a model, replaced by
    typed placeholders such as `<EMAIL_1>`; the same value gets the same placeholder. Answers are restored before the
    client sees them, whole or streamed, tool-call arguments included.
  - Prompt injection scored by a classifier on the user and tool text; flagged in shadow, blocked in enforce at or above
    the policy's threshold (0.80 by default).
- Both models run in process with ONNX Runtime, within 150 ms, fetched at pinned revisions (`ml/fetch_models.py`).
- Every replacement, flag, block or failure is a guardrail event with types and counts, never a value. Responses carry
  `x-tollgate-guardrails`, for example `secrets=replaced:1; pii=replaced:3; injection=shadow:0.01`.
- Admin API: `GET /admin/v1/policies`, `GET` and `PUT /policies/{id}` (security may change guardrails and logging,
  only administrators limits and models; audited) and `GET /admin/v1/guardrail-events`.
- The benchmark runner (`tools/Tollgate.Benchmark`): every metric of PRD section 18 on the 600 labelled prompts, with
  the CI gates. The report of the chosen models is [docs/benchmark.md](docs/benchmark.md): all gates pass, with 1.0%
  false positives, 99% recall on direct attacks and 61% on indirect ones, 100% of pattern values and credentials and
  95.5% of names replaced, and 100% restored.

Done on Day 3:

- Rate limits per key: requests and tokens per minute, and requests in flight. The excess gets 429 with Retry-After;
  every response carries `x-ratelimit-remaining-requests` and `x-ratelimit-remaining-tokens`.
- Monthly budgets per team and per application, with reservations. A hard budget answers 402 `budget_exceeded` before
  spend can pass the limit, also under concurrent requests; a soft budget admits and records a warning. Warnings at the
  budget's percentage (80 by default) and at 100%. Responses carry `x-tollgate-budget-remaining-usd`.
- The ledger: a row for every request, rejected ones included, with tokens as the provider reported them, cost at the
  price in force, timings, fallback count and a hash of the prompt (never its text). Rows are written in batches by a
  bounded buffer, off the request path. Budget totals are rebuilt from the ledger at start-up.
- Admin API: `GET /admin/v1/usage/summary` by team, application, model or day, and budgets (`GET`, `POST`,
  `GET /{id}`, `PUT /{id}`).
- Fallback to the next target of an alias when one fails before the first byte, and a circuit breaker per target.

Done on Day 2:

- Proxy API: `POST /v1/chat/completions` (with and without streaming) and `GET /v1/models`, in the OpenAI shapes.
  The official OpenAI SDKs for .NET, Python and JavaScript work with only a new base URL and key.
- Virtual key authentication from an in-memory policy cache. New, rotated and revoked keys take effect on the next request.
- Model aliases routed to one provider target. The provider gets its own credential and the target model name. Every
  other field passes unchanged, and no client header (Authorization, cookies) is forwarded.
- Time limits on provider calls: 5 s to connect, 30 s to the first byte, 30 s of silence in a stream, 300 s in total.
- The error contract: the OpenAI error envelope with a stable code and the request identifier. The response headers
  `x-tollgate-request-id`, `x-tollgate-served-by` and, without streaming, `x-tollgate-cost-usd`.

Done on Day 1:

- Solution skeleton: Core (domain), Infrastructure (EF Core on PostgreSQL), Gateway (ASP.NET Core), the simulated provider, tests.
- Data model and the initial migration. The request ledger is partitioned by month. The gateway's database role may only
  append to the ledger and the audit trail.
- Console sign-in: password with lockout after 5 failures, and a role picker for the demonstration. Roles are Administrator,
  Finance and Security, and endpoints are authorised by capability.
- Admin API for teams, applications and virtual keys (create, list, rotate, revoke). A key's secret is shown once and
  stored only as a SHA-256 hash. Every change writes an audit event in the same transaction.
- Simulated provider with the six models of PRD section 18.2.
- Benchmark prompt generator: 600 labelled prompts, reproducible from a fixed seed.
- CI workflow, compose stack and smoke test.

Later: the CSV export, the route and price endpoints, and a guardrail classifier that fits one processor
([docs/load-test.md](docs/load-test.md)).

## Quick start

Requires Docker, and Python 3 once to fetch the guardrail models (about 1 GB from Hugging Face, at pinned revisions,
checked by hash; compose mounts them into the gateway, and only the release image used for deployment carries them;
they are never committed):

```
pip install -r ml/requirements.txt
python ml/fetch_models.py
python ml/quantize.py
```

Then one command starts the database, the maintenance step, the simulated provider and the gateway:

```
docker compose up --build --wait
python deploy/smoke.py
```

Without the models the gateway still runs: readiness reports Degraded, names are not detected, and each policy's
failure setting decides what happens to requests that need the classifier.

| Service | Address |
|---|---|
| Console and gateway | http://localhost:8090 (API description at `/openapi/v1.json`) |
| Simulated provider | http://localhost:8091 |
| PostgreSQL | localhost:5434, database `tollgate` |

Open the console at http://localhost:8090 and choose a demonstration role; [docs/demo.md](docs/demo.md) walks through
it. The first start seeds a month of synthetic history. A database created before Day 5 has none: recreate it with
`docker compose down -v` (this deletes the local database), then start again.

Sign in to the admin API as a demonstration user of a role:

```
curl -s -X POST http://localhost:8090/admin/v1/auth/demo -H "Content-Type: application/json" -d '{"role":"administrator"}'
```

Call the proxy with any OpenAI SDK. Create a key in the admin API (`POST /admin/v1/applications/{id}/keys`), then set:

```
OPENAI_BASE_URL=http://localhost:8090/v1
OPENAI_API_KEY=<the tg_... secret>
```

```python
from openai import OpenAI
client = OpenAI()  # reads the two variables above
print(client.chat.completions.create(model="chat-default", messages=[{"role": "user", "content": "Hello"}]).choices[0].message.content)
```

`tests/sdk/run.py` does exactly this with the .NET, Python and JavaScript SDKs.

Stop with `docker compose down` (add `-v` to delete the database).

### If mcr.microsoft.com is blocked

The Dockerfiles use the official .NET images by default. On networks that cannot reach mcr.microsoft.com, build local
equivalents from Docker Hub and point compose at them:

```
pwsh deploy/base-images/build.ps1      # or: sh deploy/base-images/build.sh
```

Then add the two `TOLLGATE_SDK_IMAGE` and `TOLLGATE_RUNTIME_IMAGE` lines from `.env.example` to `.env`.

## Development

Requires the .NET 10 SDK (see `global.json`), Docker for the integration tests, and Python 3 for the benchmark tools.

```
dotnet build Tollgate.slnx
dotnet test tests/Tollgate.UnitTests
dotnet test tests/Tollgate.IntegrationTests      # starts PostgreSQL 17 with Testcontainers
python benchmark/generate.py --check
```

The guardrail benchmark (needs the models and the prompt set) and the check that .NET scores match Python:

```
python benchmark/generate.py
dotnet run --project tools/Tollgate.Benchmark -c Release -- --gate
dotnet run --project tools/Tollgate.Benchmark -c Release -- --parity scores.json
python ml/parity.py scores.json
```

SDK smoke tests against a running stack (`docker compose up --build --wait` first):

```
pip install -r tests/sdk/python/requirements.txt
npm ci --prefix tests/sdk/js
python tests/sdk/run.py
```

The console (Node.js 24). `npm run dev` serves it on http://localhost:5174 with hot reload and sends API calls to the
gateway on 8090 (or `TOLLGATE_GATEWAY`). The end-to-end test runs the scripted demonstration against a running stack; it
needs a Chromium (`npx playwright install chromium`) or, with `PW_CHANNEL=chrome`, an installed Chrome:

```
cd console
npm ci
npm run dev
npm run typecheck
npm run build
npm run e2e
```

To run the gateway from the IDE, start only the database (`docker compose up -d db`) and use the `Development` profile:
it connects to localhost:5434 as the owner and runs migrations and the seed at start-up. The database password for
development goes in User Secrets, never in a settings file:

```
dotnet user-secrets --project src/Tollgate.Gateway set "ConnectionStrings:Default" "Host=localhost;Port=5434;Database=tollgate;Username=tollgate_owner;Password=<your local password>"
```

## Layout

| Path | Contents |
|---|---|
| `src/Tollgate.Core` | Domain: entities, key format, sign-in policy, outcomes and error codes. No storage or hosting dependency. |
| `src/Tollgate.Admission` | Key authentication, the policy cache, rate limits, budgets with reservations. |
| `src/Tollgate.Routing` | Provider registry, forwarder, stream rewriting, time limits, circuit breaker. |
| `src/Tollgate.Accounting` | The ledger writer: bounded buffer, batched writes, flush at shutdown. |
| `src/Tollgate.Guardrails` | Credential and personal-data patterns, placeholders and restoration, the ONNX classifier and name detector, the guardrail pipeline. |
| `src/Tollgate.Infrastructure` | EF Core context, migrations, ledger partitions, role privileges, demonstration seed. |
| `src/Tollgate.Gateway` | Host: proxy API, admin API, console authentication, health, OpenAPI. Also the `migrate` and `healthcheck` commands. |
| `console/` | The console: `src/pages` one file per screen, `src/api.ts` the admin API client and types, `e2e/` the scripted demonstration. Built into the gateway image and served from `wwwroot`. |
| `tools/Tollgate.Benchmark` | The guardrail benchmark runner: the shipped pipeline and models over the labelled prompts, with the CI gates. |
| `tools/Tollgate.LoadTest` | The load test of PRD section 18.5, with the CI gate. |
| `tools/Tollgate.FakeProvider` | Simulated OpenAI-compatible provider: `fake-fast`, `fake-echo`, `fake-slow`, `fake-500`, `fake-429`, `fake-drop`. |
| `tests/` | Unit tests, integration tests (real PostgreSQL and the simulated provider), and `tests/sdk` with the three SDK smoke tests. |
| `benchmark/` | Prompt generator. Generated data goes to `benchmark/data/` and reports to `benchmark/reports/`; neither is committed. |
| `ml/` | Model download and quantisation at pinned revisions, and the Python parity check. Models go to `models/` (not committed). |
| `deploy/` | Dockerfiles (with a `release` target that carries the models), database init script, base images, smoke test, load-test compose override. |
| `infra/` | Bicep template of the Azure deployment and its parameters. |
| `docs/demo.md` | The scripted demonstration. |
| `docs/decisions.md` | Decisions taken during the build, including where the code differs from the PRD. |

## Configuration

Settings use the standard .NET names; in containers use double underscores, for example `ConnectionStrings__Default`.

| Setting | Meaning |
|---|---|
| `ConnectionStrings:Default` | PostgreSQL connection. The gateway uses the restricted role `tollgate_app`; `migrate` uses the owner. |
| `Database:MigrateOnStart` | Run the maintenance step at start-up (Development only). |
| `Demo:Enabled` | Seed demonstration data and allow the role picker sign-in. |
| `Demo:History` | Seed a month of synthetic history with the demonstration data (compose and Development: on). |
| `Console:Path` | Folder of the built console (`wwwroot`; Development: `../../console/dist`). |
| `Demo:UserPassword` | Password of the demonstration users; random when unset. |
| `Demo:Traffic:RequestsPerMinute` | Live demonstration traffic the gateway sends to itself (D-54). 0, the default, is off; Azure uses 6. |
| `Jwt:SigningKey` | Console token key, at least 32 bytes. Required unless Development or the demonstration is enabled. |
| `Jwt:LifetimeMinutes` | Console access token: 15 minutes, renewed from the session cookie (D-60). |
| `Session:IdleMinutes`, `Session:AbsoluteHours` | A console session ends after 120 minutes unused or 12 hours in all. |
| `Email:Provider` | `Smtp`, or `PickupDirectory` (writes .eml files; development and the demonstration only). |
| `Email:PublicUrl`, `Email:FromAddress`, `Email:FromName` | The console address used in links (https in production), and the sender. |
| `Email:Smtp:Host`, `Port`, `Username`, `Password`, `Security` | The relay. Port 587 with STARTTLS (required) or 465 with TLS. The password is a secret. |
| `KeyVault:Uri`, `KeyVault:ClientId`, `KeyVault:Prefix` | Production secrets from Azure Key Vault with a managed identity; the prefix (`gateway` or `jobs`) selects the secrets (D-61). |
| `Limits:*` | Request body size, admin requests per minute per user, sign-in attempts per minute per address (5), invitation and reset actions per minute per address (10), session refreshes per minute per address (120), proxy requests with an invalid key per minute per address (60). |
| `Ledger:FlushMs`, `Ledger:BufferSize` | Ledger write interval and buffer: 1,000 ms and 10,000 rows. When the buffer is full the proxy answers 503. |
| `Providers:{name}:BaseUrl`, `Providers:{name}:ApiKey` | Provider address and credential. Only from configuration or a secret store. |
| `Routing:*TimeoutMs` | Connect, first-byte, idle and total limits of a provider call: 5,000, 30,000, 30,000 and 300,000 ms. |
| `Routing:CircuitBreaker:*` | Failure ratio 0.5, at least 10 calls, in a 30 s window; the circuit stays open 30 s. |
| `Guardrails:InjectionModel`, `Guardrails:NamesModel` | Paths of the two ONNX files (compose: `/models/injection/model.onnx` and `/models/names/model.int8.onnx`). Empty: that model is not loaded. |
| `Guardrails:ClassifierTimeoutMs`, `Guardrails:NamesTimeoutMs`, `Guardrails:NameConfidence` | 150 ms each, and 0.80. |
| `PolicyCache:RefreshSeconds` | Full refresh of keys, policies, routes and prices (60). Key changes through the admin API refresh at once. |

Secrets never go into source, settings files or images. Use User Secrets locally, `.env` for compose (git-ignored), and
Azure Key Vault in production (D-61).

### Accounts and email

Console accounts are invite-only (D-60). On a new installation, invite the first administrator once the stack runs; the
gateway sends the email:

```
docker compose run --rm --no-deps migrate invite-admin you@example.com "Your Name"
```

After that, administrators invite users on the Users screen. The local stack does not send real mail: messages are
written to `artifacts/mail` as .eml files (open them in any mail client; the link and code inside are live, so the folder
is git-ignored). To send real mail, for example through Gmail with an app password, keep the settings in User Secrets:

```
dotnet user-secrets --project src/Tollgate.Gateway set "Email:Smtp:Host" "smtp.gmail.com"
dotnet user-secrets --project src/Tollgate.Gateway set "Email:Smtp:Username" "you@gmail.com"
dotnet user-secrets --project src/Tollgate.Gateway set "Email:Smtp:Password" "<16-character app password>"
```

`dotnet run` in Development reads them directly (set `Email:Provider` to `Smtp` there too). For the compose stack add
`-f compose.secrets.yaml`, which mounts the User Secrets file read-only into the gateway container.

## CI

`.github/workflows/ci.yml` runs on every push and pull request:

- Build with warnings as errors, unit tests and integration tests.
- Check that the migrations match the model.
- Check for vulnerable packages.
- Validate the benchmark prompt set.
- Fetch the guardrail models (cached), run the guardrail benchmark with its gates, and check classifier parity with Python.
- Type-check, build and audit the console.
- Scan for secrets with gitleaks.
- Start the compose stack, run the smoke test, run the OpenAI SDKs for .NET, Python and JavaScript through it, and run
  the scripted demonstration in Chromium with Playwright (the attack step needs the models from the benchmark job's
  cache and is skipped without them).
- Run the short load test against the same stack with the gateway limited to one processor, gated at p95 30 ms of
  added latency with pattern guardrails ([docs/load-test.md](docs/load-test.md)).

`.github/workflows/deploy.yml` runs after a green CI run on `main` and deploys to Azure
([docs/deployment.md](docs/deployment.md)). It does nothing until the repository variable `DEPLOY_ENABLED` is `true`.

The gitleaks action needs a free licence key (`GITLEAKS_LICENSE`) only for repositories owned by an organisation.
