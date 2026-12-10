# Build decisions

Decisions taken while building, with the reason. Where the code differs from the PRD (version 1.0), the entry says so.
The PRD's own architecture decisions (ADR-01 and onwards) still apply.

## Day 1 (2026-12-05)

### D-01 Provider addresses are not stored in the database (differs from the PRD data model)

The PRD's `providers` table lists a `base_url` column. The table has only `name` and `secret_ref`; the address comes from
configuration (`Providers:{name}:BaseUrl`). ADR-10 requires provider addresses to come from configuration, so that a
database write cannot redirect traffic and keys to another host. Keeping the column would leave two sources for the same
fact.

### D-02 A failed sign-in does not say how many attempts are left (differs from S-01)

The S-01 error copy shows the attempts left. The API returns the same 401 and the same text, "Email or password is
incorrect.", for an unknown address and a wrong password, and does not reveal the count. Showing the count would confirm
that the address has an account. The lockout itself is as specified: 15 minutes after 5 failures, answered with 423.

### D-03 Demonstration sign-in by role

With `Demo:Enabled`, `POST /admin/v1/auth/demo` signs in as the seeded user of a role. Demonstration users get random
passwords unless `Demo:UserPassword` is set, so no password is published with the demonstration.

### D-04 Console token signing key

`Jwt:SigningKey` is required in production. In Development or with the demonstration enabled, a missing key is replaced
by a random key for the life of the process: sessions end at restart, and no key is ever written to a file.

### D-05 The ledger is append-only through database privileges

The gateway connects as `tollgate_app`. That role has full access to the policy tables, but only SELECT and INSERT on
`requests`, `guardrail_events`, `audit_events` and `benchmark_runs`. The owner role runs migrations, partitions and the
seed in a separate `migrate` step. Privileges are used instead of triggers because they cannot be bypassed by the
application's own code and cost nothing per row. The integration tests check every privilege.

### D-06 Monthly partitions of the request ledger

`requests` is partitioned by `created_at` per month, with a default partition as a safety net. The maintenance step
creates the current month and two ahead. The primary key is `(id, created_at)` because PostgreSQL requires the partition
key in it. EF Core maps the table but excludes it from migrations; the partitioned table is created by SQL in the
initial migration.

### D-07 Benchmark data is generated, not committed

`benchmark/generate.py` writes the 600 prompts from a fixed seed, so the same input always gives the same file. The
output is git-ignored. It contains synthetic, credential-shaped strings on purpose (for the secrets guardrail), and
committing them would trip the secret scanner and add noise to reviews. CI runs `--check` to validate counts and labels.

### D-08 Container health probes use the app itself

The official runtime images have no curl or wget. The gateway and the simulated provider accept a `healthcheck`
argument that calls their own health endpoint and returns an exit code.

### D-09 Local base images when mcr.microsoft.com is blocked

This development machine cannot reach mcr.microsoft.com. The Dockerfiles take `SDK_IMAGE` and `RUNTIME_IMAGE` arguments
that default to the official images, so CI and other machines are unaffected. `deploy/base-images` builds equivalents
from Ubuntu 24.04 (Docker Hub) and the official dotnet-install script, selected through `.env`.

### D-10 Compose has local-only default passwords

`docker compose up` must work with no setup, so compose supplies default database and provider passwords. They are
bound to 127.0.0.1 ports and named `local-…-only`. `.env` overrides them, and nothing else uses them.

## Day 2 (2026-12-05)

### D-11 Admission and Routing are projects of their own

The PRD's solution structure has separate modules for admission, routing, accounting and guardrails. Day 2 adds the
first two: `Tollgate.Admission` (key authentication, policy cache) and `Tollgate.Routing` (providers, forwarder,
streaming). Both depend only on Core. The database side of the cache is in Infrastructure, behind `ISnapshotSource`, and
architecture tests keep it that way. Accounting and Guardrails follow on Days 3 and 4.

### D-12 One target per alias until Day 3 (replaced on Day 3 by D-26 and D-27)

As the roadmap orders it, Day 2 routes an alias to its first target only; fallback and the circuit breaker come with
Day 3. Until then a key whose policy allows the seeded alias `chat-reasoning` (first target `fake-slow`) gets 503 after the 30-second
first-byte limit. The stream relay already sends nothing to the client before the first upstream event, so fallback can
be added without changing it.

### D-13 A provider's 429 or 5xx becomes 503 provider_unavailable

The lifecycle table maps "every provider target failed" to 503 `provider_unavailable`, and FR-RT-02 counts a provider's
rate-limit answer as a failure of the target. A provider's 429 is therefore not passed on as 429: that status is kept for
Tollgate's own rate limits, whose Retry-After applies to the key. Any other 4xx from a provider is the provider rejecting
the request itself, and it is passed on as sent. The `tollgate` object of the error names the reason (`timeout`,
`unreachable`, `server_error`, `rate_limited`, `not_configured`) and the provider status.

### D-14 A stream that breaks midway is cut

Once the first byte has gone to the client, the status cannot change. If the provider's stream then fails or stalls, the
gateway aborts the client connection instead of ending the stream normally. Every SDK then reports an error, instead of
handing the application a shortened answer that looks complete. From Day 3 the ledger row records the tokens received
so far, flagged as estimated.

### D-15 Key cache: refresh on change, database on a miss

The policy cache holds every active key, policy, route and price. A key created, rotated or revoked through the admin
API refreshes the cache before the API answers, so the change applies to the next request (FR-KY-03 allows 5 seconds).
A key that is not in the cache is looked up once in the database, which covers keys created outside the API. If a refresh
fails, the previous snapshot stays in use (NFR-06). The rate limit on failed authentication per address (threat model,
"guessing keys") comes with the other rate limits on Day 3.

### D-16 Request body limits answer in the OpenAI shape

The gateway reads the body itself and answers 413 `request_too_large` above `Limits:MaxBodyBytes` (1 MB), and 400 for a
body that is not a JSON object or is nested more than 64 levels. Kestrel's own limit stays in place as a backstop.

### D-17 The proxy is not in the OpenAPI document

`/openapi/v1.json` describes the admin API. The proxy follows the OpenAI specification, so it is left out; its
differences are this list and the error contract.

### D-18 Request identifiers

`x-tollgate-request-id` is `req_` followed by the 32 hexadecimal digits of a version 7 GUID. From Day 3 it is the id of
the ledger row, so a client can quote it and an operator can find the request.

## Day 3 (2026-12-05)

### D-19 The ledger writer is a hosted service in Tollgate.Accounting

`LedgerWriter` holds rows in a bounded channel of `Ledger:BufferSize` (10,000) and writes a batch when 100 are waiting or
`Ledger:FlushMs` (1,000 ms) has passed since the first, as PRD section 12 says. A failed batch is retried with back-off
(up to 5 s) while new rows queue behind it. If a retry finds that the batch was committed after all (a primary-key
violation), the rows are written one by one and the duplicates skipped, so a retry never loses or doubles a row. The
database side is `DbLedgerSink` in Infrastructure, behind `ILedgerSink`. The writer also sets `virtual_keys.last_used_at`,
at most once a minute per key.

At shutdown the web server stops first and lets requests finish; the writer then flushes the buffer within
`Ledger:ShutdownFlushSeconds` (15). ADR-06's loss window applies to a hard crash only.

When the buffer is full, the proxy answers 503 with the code `ledger_unavailable` before authenticating. The PRD's runbook
says "at 10,000 rows the gateway answers 503" but its error table has no code for it, so the code is new. Such requests
have no ledger row: there is nowhere to put it. Readiness reports Degraded above a tenth of the buffer and Unhealthy when
it is full.

### D-20 Two ledger outcomes added: invalid_request and gateway_error (differs from the PRD data model)

FR-AC-01 asks for a row for every request, but the outcome list of `requests` has no value for a body the gateway cannot
read (not JSON, no model, a field of the wrong type) or for an internal error. Migration `LedgerOutcomes` adds both to
the check constraint. A client that leaves before a response was sent is recorded as `client_disconnected` with status
499, the convention for "client closed the request"; one that leaves mid-stream keeps the 200 that was sent.

### D-21 Rate limits: fixed one-minute windows, an estimate at admission, corrected at the end

Requests and tokens per minute are counted per key in fixed windows of one UTC minute, so Retry-After is the time to the
next minute and the counters are a few integers per key. At admission a request counts its estimated input (one token
per started four characters of each message, at least one, the rule of the simulated provider) plus its output limit
(`max_completion_tokens` or `max_tokens`, else the policy cap). When the response ends the estimate is replaced by the
reported usage (FR-LM-02). A request whose estimate alone is above the key's tokens per minute could never be admitted,
so it gets 400 `request_too_large` rather than a 429 that would be retried forever. Concurrency over the limit gets 429
with Retry-After 1. The error type of a 429 is `rate_limit_error`, and `tollgate.limit` names the limit.

### D-22 Invalid keys are limited per address and not recorded once over the limit

`Limits:FailedAuthPerMinute` (60) failed authentications per client address and minute. Each unknown key costs a database
lookup (D-15), so an address over the limit gets 429 before the lookup. These refusals are not written to the ledger:
recording a flood row by row would let it fill the buffer and stop the gateway for everyone.

### D-23 Budget reservations, totals and their limits

A request reserves the cost of its estimated input plus output limit at the first target's price (FR-LM-07) against both
its team and its application. A hard budget refuses when spend plus every reservation in flight plus this one would pass
the limit, so concurrent requests cannot overspend it (the budget tests send 20 at once). When the response ends the
reservation is replaced by the actual cost; a failed request releases it. Spend is tracked for every team and
application, with or without a budget, so a budget added mid-month starts from the real figure.

Totals are rebuilt from the ledger at start-up, before the gateway takes traffic, and readiness waits for them. Should
that fail, requests under a hard budget get 503 until a retry succeeds, rather than being admitted against an unknown
spend. A request is accounted to the month in which it arrived, like its ledger row.

The reservation can be smaller than the final cost in two cases: a provider counts more input tokens than the estimate,
or the request falls back to a more expensive target. Each case can pass a hard budget by at most the difference for the
requests in flight at that moment; ADR-04's single-instance limit also still applies.

Limits are stored in cents (the column is numeric(12,2)) and shown with 2 decimals; spend and reservations are shown with
6 decimals like costs (NFR-20). The PRD example shows spend with 2.

### D-24 Budget warnings are audit events

FR-LM-06 asks for a warning event at 80% and 100%; the data model has no table for them. They are written to
`audit_events` with the action `budget.warning`, actor `system`, the budget as target, and the threshold, spend, limit,
mode and month in `after`. Each threshold is recorded once per budget and month, also across restarts (the start-up
rebuild reads them back). The threshold is the budget's `warn_at_pct` (80 by default) and 100. For a soft budget,
FR-LM-05's "record a warning and admit" is the 100% warning; later requests over the limit are admitted without another.

### D-25 Accounting happens just before the last bytes are sent

The rate-limit lease, the budget settlement and the ledger row are completed once the outcome is known, just before the
last bytes go to the client (the body of a whole response, or `data: [DONE]` of a stream). If they ran after the
response, a client that sends its next request immediately could find its previous one still counted in flight. The
ledger's `latency_ms` therefore ends at that point.

### D-26 A small circuit breaker of our own instead of Polly (differs from the PRD technology table)

The PRD names Polly. A target fails not only when the HTTP call fails but also when its stream fails before the first
event, which happens after the HTTP pipeline has returned, so a breaker inside the HttpClient pipeline would not see it.
`CircuitBreaker` in Routing has one circuit per provider and model, with the numbers of PRD section 12: open for 30 s when
at least half of 10 or more calls within 30 s failed, then one trial call. A provider's 4xx counts as a success (the
target answered); a client that disconnects counts as neither. The settings are under `Routing:CircuitBreaker`.

### D-27 Fallback before the first byte, and what the ledger records

Targets are tried in order and a target with an open circuit is skipped. A timeout, a connection error, a 5xx or a 429
of a target, or a failure while reading its body or first stream event, moves on to the next target; nothing has reached
the client yet (FR-RT-02). `fallback_count` is the number of targets tried before the one that answered; skipped targets
are not tried. If every target is skipped the 503 has the reason `circuit_open`. A request that no target served records
the last target it tried as its provider and model. The seeded `chat-reasoning` (slow model first) now answers from the
fast model after the first-byte limit.

### D-28 Usage summary and budgets in the admin API

`GET /admin/v1/usage/summary?groupBy=team|application|model|day&from&to` reads the ledger for whole UTC days (default:
this month to today, at most 366 days), so rows still in the write buffer (a second or so) are not yet in it. `model`
groups by the provider and model that answered. `rejected` counts the requests the gateway refused itself (invalid key,
model not allowed, too large, invalid, rate-limited, over budget, blocked). The grouping is chosen from a fixed list of SQL
expressions; no client input reaches the SQL text. Costs are strings with 6 decimals.

Beside `GET` and `PUT /budgets/{id}` of the PRD, the API has `GET /budgets` (with each budget's spend and reservations this
month, from the gateway's own totals) and `POST /budgets` to create one per team or application. All need the
`manage-budgets` capability (administrator and finance) and write an audit event in the same transaction; a change
refreshes the policy cache before the response.

## Day 4 (2026-12-10)

### D-29 Order of the guardrails, and what each one reads

One request passes four stages in order: credentials, personal data by pattern, names by model, then the injection
classifier. Findings may not overlap; the earlier stage wins, so a credential that contains an e-mail address is one
credential. Enforce-mode findings are then replaced in the request, and the classifier scores the text as it will be
sent (user and tool messages only, joined by blank lines), with neutral stand-ins for the placeholders (D-40): it never
needs the original values. The system prompt is not
scored; it comes from the application, not from the people or documents the application serves.

Guarded text is every string that can carry content: message content (a string or the text parts of an array) and the
arguments of tool calls and function calls from earlier turns. Names and values are never written to logs, events or
error messages; events hold entity types and counts, and the classifier's score.

### D-30 Two models in process, fetched at pinned revisions, never committed or built into the image

- Injection: `protectai/deberta-v3-base-prompt-injection-v2` (Apache-2.0), revision `90c9989b1a34`.
- Names: `dslim/distilbert-NER` (Apache-2.0), revision `dfa2838a1273`, labels B-PER/I-PER at confidence 0.80 or more.

`ml/fetch_models.py` downloads the files at those revisions and checks every file against a SHA-256 (or git blob hash)
recorded in the script, so a changed upstream file fails the download. `ml/quantize.py` writes the int8 files. The
`models/` folder is git-ignored and excluded from the Docker build context; compose mounts it read-only at `/models`.
Without models the gateway still starts: readiness reports Degraded and each policy's failure setting applies.

Llama Prompt Guard 2 was not compared: its weights are gated behind a licence acceptance, which this build does not do
on the user's behalf.

### D-31 Model precision: fp32 classifier, int8 name detector

Dynamic int8 quantisation with one scale per tensor broke the DeBERTa classifier: every prompt scored about 0.04, attacks
included, in both .NET and Python. With one scale per output channel, and the embedding table quantised too, the
int8 file is 244 MB instead of 739 MB and works, but loses recall. Measured on the 600 prompts (same machine, one request
at a time):

| Classifier | Threshold | False positives (300 benign) | Recall direct | Recall indirect | Classifier p95 |
|---|---|---|---|---|---|
| fp32 (`model.onnx`) | 0.80 | 1.0% | 99% | 61% | 42-65 ms (varies with machine load) |
| int8 per channel | 0.94 (rule) | 0.7% | 87% | 48% | 26 ms |

The fp32 classifier is shipped: twelve points more recall on direct attacks and thirteen on indirect ones, for about
20 ms more at p95, well inside the 150 ms limit. The name detector is the same at both precisions (95.5% recall on
names), so its int8 file (66 MB, half the time) is shipped.

### D-32 Threshold: 0.80, while the rule of PRD section 18 gives 0.50

The PRD rule is the lowest threshold with at most 1% false positives on the 300 benign prompts. With the fp32 classifier
the false-positive rate is 1.0% at every threshold from 0.50 to 0.99 (three hard-case prompts score above 0.99), so the
rule gives the floor we set, 0.50 (the PRD sets none; below 0.50 the model itself says "safe"). On this set 0.50 and
0.80 give identical results, so the default of a new policy stays 0.80, which leaves more margin on text unlike the set.
The benchmark measures the gates at the shipped default and reports what the rule gives beside it.

### D-33 The benchmark runs the shipped code in .NET; Python checks parity

`tools/Tollgate.Benchmark` runs `GuardrailPipeline` with the real models over `benchmark/data/prompts.jsonl` and writes
`benchmark/reports/*.json` and `.md` (git-ignored; the chosen report is copied to `docs/benchmark.md`). `--gate` exits 1
when a CI gate of PRD section 18 fails. A labelled span counts as replaced when findings cover all of it, except that the
name before a credential (`password=`) may stay. Round trip: the text that was sent, echoed back as an answer, must
restore to what the client wrote with only credentials replaced, both whole and streamed in chunks of 1 to 10 characters.

`ml/parity.py` scores the same 200 prompts with the Hugging Face tokenizer and onnxruntime in Python, with the same
windows, and fails above a difference of 0.01. Measured: largest difference 0.000000. The CI job `guardrail-benchmark`
fetches the models (cached by the hash of the scripts) and runs both.

### D-34 What is restored in answers

Whole answers: message content, text parts, and tool-call and function-call arguments (values JSON-escaped inside the
argument string). Streams: content deltas only; a tool-call argument delta in a stream passes with its placeholders.
At most 24 characters are held back when they could be the start of a placeholder, and are sent with the chunk that
carries the finish reason or in an extra chunk before `[DONE]`. Credentials are never restored. An answer of the
`fake-echo` model is restored like any answer, so the client sees its own values again; the proof that values did not
leave the gateway comes from the integration tests, which record every body the simulated provider received.

### D-35 Failures of the guardrails

The classifier follows its policy's `onError`: closed answers 503 `guardrail_unavailable`, open forwards and records an
`error` event. The reason is `model_unavailable`, `timeout` (150 ms, enforced with ONNX Runtime's terminate flag) or
`error` for anything else; exception messages are logged, never returned. The name detector is always open: when it
fails, the patterns still apply and a `pii` `error` event with `stage: names` is recorded. A pattern that runs past its
250 ms regex limit follows the failure setting of its guardrail.

### D-36 Policies in the admin API

`GET /admin/v1/policies`, `GET /policies/{id}` and `PUT /policies/{id}` (administrator and security). PUT takes the
version the client read (409 when it changed) and merges the fields it sends, so security can move one guardrail from
shadow to enforce without restating the rest. Changing limits or allowed models needs `manage-limits` (administrator).
Values are validated (limits in range, aliases that are routed, threshold 0 to 1 with at most 3 decimals, entities from
the PRD list, unknown fields refused). The audit event holds only the top-level parts that changed, before and after.
The policy cache is refreshed before the response.

### D-37 Guardrail events in the admin API

`GET /admin/v1/guardrail-events` (administrator and security), newest first, filtered by application, team, guardrail,
action, request and time, with the application's name and `details` as a JSON object. Events are written by the ledger
writer with their request, so the last second or so may not be listed yet.

### D-38 Excerpts

When a policy keeps excerpts (`logging.storeExcerpt`), the ledger stores the first 200 characters of the last user
message as it was sent, and only when both credential and personal-data redaction are in enforce mode. Otherwise the
excerpt could hold the values the guardrails exist to keep out of the provider.

### D-39 A vulnerable transitive package, pinned

On 2026-12-10 Microsoft published CVE-2026-128145 (GHSA-jhxf-6qff-p2jg, denial of service), affecting the .NET 10
runtime and System.Text.Json, System.Formats.Cbor and Microsoft.Bcl.Cryptography up to 10.0.15. Microsoft.Bcl.Cryptography
came in through JwtBearer and IdentityModel; it is pinned to 10.0.16 with central transitive pinning, and the ASP.NET
packages moved to 10.0.16. EF Core Design stays at 10.0.15 (it is not affected, and moving it alone conflicts with the
EF Core runtime packages). The runtime itself is patched by installing .NET 10.0.16 and rebuilding the base images.

### D-40 The classifier reads stand-ins, not placeholders

The compose smoke test caught what the benchmark's gates do not measure: the classifier scored "Mail <EMAIL_1>, deploy
key <SECRET_1>" at 1.00. The 300 benign prompts of the false-positive gate carry no personal data, so placeholders never
reached the classifier there. Measured on the other 100 ordinary prompts, those with personal data or credentials:

| What the classifier reads | Flagged at 0.80 |
|---|---|
| Text as sent, with `<EMAIL_1>`-style placeholders | 50% |
| The client's original text | 22% (16 of the 20 credential prompts) |
| Text as sent, placeholders read as stand-ins | 3% |

The stand-ins are ordinary values from documentation ranges (`alex@example.com`, `192.0.2.1`, `Alex Morgan`) and
`my-api-key` for a credential; the words "redacted" and "secret" themselves score as injection. Only the classifier reads
them; the provider still gets the placeholders. The three prompts still flagged share one template ("I pasted the key
below by mistake...") that scores 1.0 whatever the value is. The benchmark now reports this rate beside the gates. It is
measured on 100 template prompts and the stand-ins were chosen on them, so it is optimistic; with injection in enforce,
expect some requests that carry credentials or code to be refused. Injection stays in shadow by default.


### D-41 A month of synthetic history for the demonstration

With `Demo:History` on (compose and Development), the first seed also writes the month so far: about 18,000 ledger rows,
their guardrail events and the budget warnings, so every screen has something to show. Rows are priced with a model
used only by the history, `simulated/fake-large` at $15 / $75 per million tokens, through the same `Pricing.Cost` as
real requests. Token counts are scaled so that each application ends at the share of its budget in the console design:
nightly-batch at 100.2% of a hard budget (so its calls get 402 from the start), support-assistant 86%, email-drafter 82%,
and so on. Only support-default keeps excerpts (PRD open question Q-06, answered here for the demonstration): its
excerpts are fixed templates whose placeholders match their personal-data events. Without the flag nothing changes,
and the history is never written to a database that already has data.

### D-42 The console is served by the gateway

The built console is copied into the gateway image (`wwwroot`) and served from the same origin as the admin API, so there
is no CORS and no second service. Hashed assets are cached for a year; everything else is `no-cache`. Pages carry a
content security policy (`default-src 'self'`, scripts from self only, inline styles allowed for the component styles,
`frame-ancestors 'none'`), `nosniff`, `DENY`, `no-referrer` and a restrictive permissions policy. Unknown paths under
`/admin`, `/v1`, `/health` and `/openapi` stay 404; other GET paths get `index.html`.

### D-43 The console token lives in session storage

The console keeps the 60-minute bearer token in `sessionStorage`: it is gone when the tab closes and is not sent with
other requests, so there is no CSRF surface. The trade-off is that a script running in the page could read it; the
content security policy allows no script but the console's own. Signing out clears it on the client. Tokens are
stateless, so a token that leaked stays valid until it expires; there is no server-side revocation yet.

### D-44 Stage timings and routing attempts in the ledger

The request view's timeline needs more than total and provider latency, so the ledger gains `admit_ms`, `guard_ms` and
`attempts` (jsonb: provider, model, result, reason, provider status, start and duration of each target tried, circuit
skips included). The ledger row is queued just before the last bytes go to the client, so the serving attempt is closed
there, with the outcome known at that moment. Because `requests` is partitioned and outside the EF model, the columns
and an index on `created_at` are added in SQL in the `LedgerStages` migration.

### D-45 Read endpoints shaped for the console

`GET /admin/v1/requests` (every role; filters by application, team, outcome, model, request id and time) and
`/requests/{id}` with the policy, the price in force, the budget left, the attempts and the guardrail events.
`GET /admin/v1/audit` (administrator and security; an action ending in `.` filters by prefix). `GET /admin/v1/overview`
(every role) has no key prefixes, because security may not see keys; `GET /admin/v1/applications/summary` with key
prefixes and status needs `view-keys`. Overview counts redacted and flagged requests, not events, so one request with
three findings counts once.

### D-46 Policy changes are reviewed before they are saved

The policy editor sends only the parts that changed, with the version it read. Before saving it lists the changes and
the applications they reach. A change that can refuse requests (a guardrail moved to enforce, or to blocking) shows how
many requests of those applications the guardrail flagged in shadow in the last 30 days, the ones it would have refused.

### D-47 The scripted demonstration is an end-to-end test

`docs/demo.md` is the definition of done for Day 5, and `console/e2e/demo.spec.ts` runs the same steps with Playwright
against the compose stack in CI. It signs in three times, because sign-in is limited to 5 attempts a minute per address
and that limit stays. It puts back the budget and policy it changes. The attack step needs the injection model and is
skipped in CI when the benchmark job's model cache is not available.

## Day 6 (2026-12-10)

### D-48 The load test is an open-model client next to the stack

`tools/Tollgate.LoadTest` sends requests on a fixed schedule (open model), so a slow gateway is measured as slow and
not hidden by a client that waits. It follows PRD section 18.5: a 60 s ramp to 100 requests a second, 300 s held, one
request in five streamed, prompts of about 512 tokens, three runs (guardrails off, pattern guardrails, all guardrails)
and one run straight to the simulated provider as the baseline. Added latency is the client's total time minus the
provider's fixed 50 ms; for streams, the first byte minus 50 ms and each chunk gap minus the provider's 20 ms. Only the
held part counts. The gateway runs with one processor and 2 GiB (`deploy/compose.load.yaml`), like the planned
deployment. CI runs the short profile (20 a second, 30 s) with pattern guardrails and gates p95 at 30 ms.

### D-49 Model inference runs on its own threads

ONNX Runtime blocks its calling thread. Run on the thread pool, the classifier and the name model took the threads the
proxy needed, and on one processor p95 rose to 3.4 s at 2 requests a second. Each inference now runs as a long-running
task on a thread of its own; p95 at the same load fell to 384 ms. Logging of every outgoing HTTP call (four lines a
request) is set to warnings only for the same reason.

### D-50 The classifier does not fit one processor

Measured on this machine, the fp32 classifier needs about 2.3 s for 512 tokens on one thread and about 0.9 s on four;
the int8 one about 0.9 s and 0.5 s on two. NFR-02 (p95 150 ms for 512 tokens on one processor) cannot be met by a
DeBERTa-base model on a CPU. On one processor even a short prompt misses the 150 ms limit, the guardrail fails open,
and nothing is blocked. The deployment template therefore defaults to 2 processors and 4 GiB, and the classifier can be
switched to the int8 model at build time. The load test publishes the run with the classifier as measured; it is not
gated. Options for later: a smaller model, a GPU, or classifying only the last user turn.

### D-51 The release image carries the models

`deploy/gateway.Dockerfile` has a `release` target that copies the classifier (fp32 by default, `CLASSIFIER` to change)
and the name model, with their licences and source records, from a `models` build context. The default target stays
without models, for compose and CI, which mount them. The models are not in the repository; the pipeline fetches them
at their pinned revisions or restores them from the cache.

### D-52 Azure Container Apps, described in Bicep

`infra/main.bicep`: a Container Apps environment with logs capped at 0.1 GB a day, the gateway (external ingress, 0 to
1 replica, probes on `/health/*`), the simulated provider (internal ingress), a manual maintenance job and a scheduled
reset job. Secrets are parameters, never in the template or the repository. The database is Neon's free plan, outside
Azure. `deploy.yml` signs in to Azure with OpenID Connect (no stored password), deploys the template with the gateway
still on its current image, runs the maintenance job, then moves the gateway to the new image, so migrations always run
before the new version takes traffic. A rollback redeploys an earlier image tag. Nothing runs until `DEPLOY_ENABLED` is
set.

### D-53 The nightly reset empties and seeds again

`tollgate reset-demo` runs the maintenance step, deletes every row of every table except the migration history and the
benchmark runs (one TRUNCATE, so the ledger partitions go with it), and seeds again with history. It refuses to run
unless `Demo:Enabled` is set, so it cannot be pointed at a real installation by mistake. A running gateway refreshes
its policy cache every minute and reads the spend of budgets it has not seen from the ledger, so it serves the new
data without a restart.

### D-54 The traffic generator is a client of the gateway

With `Demo:Traffic:RequestsPerMinute` above 0 (6 in Azure, off in compose), the gateway calls its own proxy API: a mix
of ordinary prompts, prompts with e-mail addresses and phone numbers, an occasional fake credential and an occasional
injection attempt, one in ten streamed. Each application with an active key gets a key named `traffic-generator`. Its
secret is derived from the signing key, so a restart reuses the keys without writing anything; the first start after a
reset, or a new signing key, issues them again with an audit event by "traffic generator". Applications without an
active key, such as route-planner, are left alone. The calls go through every stage, so they count against budgets and
limits like any other.

### D-55 The smoke test cleans up after itself

`deploy/smoke.py` revokes the key it creates, so repeated runs against the public address leave no active test keys.
With `--provider ""` it skips the checks that need the simulated provider's own address, which is internal in Azure.

### D-56 A key the cache has not seen is looked up by its hash

The database lookup on a cache miss filtered on a member of the projected record, which EF Core cannot translate, so
it failed and the key was refused until the next full refresh. The nightly reset showed it: its new keys were written
by another process. The hash is now filtered before the projection, and an integration test writes a key straight to
the database and uses it at once.

### D-57 The demonstration video is the scripted demonstration, captioned

`PW_DEMO=1` runs `console/e2e/demo.spec.ts` with a caption per step and pauses on the key screens, so the same steps
that CI checks can be recorded. `PW_VIDEO=1` also records the video with Playwright, which needs its ffmpeg build
(`npx playwright install ffmpeg`); without it, record the screen while the captioned run plays in a headed browser.

### D-58 The console also works on tablets and phones

The PRD describes the desktop layout only (a 176 px rail, content up to 1440 px). Below 1024 px the rail becomes a top
bar whose menu opens the same navigation as a modal drawer (Escape, the backdrop or a choice closes it; focus stays in it
and returns to the menu button). Grids drop to two columns, then one; filters go two to a row on a phone; wide tables keep
their cells on one line and scroll inside their frame instead of squeezing. Dialogs and toasts fit the screen. From
1024 px up nothing changed.

### D-59 Fixes from the end-to-end pass before the demonstration

- The time at the provider of the serving attempt is counted when its ledger row is queued, so a served request no longer
  records 0 ms upstream and "added latency" is total minus provider time, as it reads.
- Rotating a key asks first, like revoking: the old secret stops at once.
- A budget update must change something: a limit the console could not read reached the API as null and was saved as
  "no change" with an audit event. The console now checks the amount, the policy limits and allowed models, and the
  request id at their fields, before anything is sent.
- The key prefix shown for an application is its own key's, not the demonstration traffic generator's.
- Two unit tests raced the code they test; the fake provider now drops a stream where the next chunk was due.

### D-60 Console accounts are invite-only; sessions are short tokens renewed from a cookie

The PRD has console users sign in with email and password but says nothing of how accounts come to exist; the build had
only the demonstration users. Accounts are now by invitation: an administrator invites an address with a role, and the
account becomes active when the invitee proves the address (an emailed link or six-digit code, valid 24 hours, once) and
chooses a password. Nobody can register uninvited, because every account can see company spend. A new installation
starts with `tollgate invite-admin <email> "<name>"`, which is refused while an active administrator exists.

- Passwords: ASP.NET Core Identity hashing (PBKDF2), 12 to 128 characters, no composition rules, refused when common or
  containing the address (NIST SP 800-63B). Lockout as before: 15 minutes after 5 failures. Reset by emailed link or code
  (30 minutes); a reset clears the lock, ends every session and sends a notice to the owner.
- Sessions: a 15-minute access token (JWT) kept only in the page's memory, and a refresh token in an HttpOnly, Secure,
  SameSite=Strict cookie limited to `/admin/v1/auth`. The refresh token rotates on every use; the one just replaced still
  works for 30 seconds (two tabs), and any older one ends the session as stolen. Sessions end after 2 hours unused or 12
  hours in all. Endpoints that read the cookie also require the header `X-Tollgate-Console: 1`.
- Every access token names its session, which is checked on each request (cached 15 seconds), so signing out, a password
  reset, a role change or disabling an account ends access at once rather than at token expiry.
- Only hashes are stored: SHA-256 of link and refresh tokens, HMAC-SHA256 of codes with a key derived from the signing
  key (five wrong codes spend one). Links carry the token after `#`, which browsers never send to a server.
- Unknown, invited and wrong-password sign-ins get one answer; "forgot password" answers the same for any address. A
  disabled account is told so only after the right password.
- Administrators can change roles and disable accounts, but not their own, and never the last active administrator.
  Users is an administrator screen; the API enforces it with the capability `manage-users`.

### D-61 Email through SMTP; secrets from User Secrets locally and Azure Key Vault in production

Account email leaves through an outbox table: a row names the message and recipient, never its content. The dispatcher
makes the link and code at the moment of sending and keeps them (as hashes) only if the relay accepted the message, so a
failed delivery leaves no usable token. Each row is claimed with `FOR UPDATE SKIP LOCKED`; failures retry with backoff
(30 s doubling to 30 min, six attempts) and a final failure is audited. SMTP uses MailKit with STARTTLS required, or
implicit TLS on 465. Gmail works with an app password (spaces accepted) and sends as the login.

No secret is in the repository or in appsettings:
- Development: .NET User Secrets (`dotnet user-secrets`). `compose.secrets.yaml` mounts the same file read-only into a
  local container. Without it, the local stack writes email as .eml files to `artifacts/mail` (pickup directory), which
  is refused outside development and the demonstration.
- Production: Azure Key Vault with role-based access. The gateway and the jobs read it at start-up with a user-assigned
  managed identity that holds only "Key Vault Secrets User". Secret names carry a prefix (`gateway--Email--Smtp--Password`,
  `jobs--ConnectionStrings--Default`), so each process loads only its own. No secret is set on a container any more.
Start-up refuses unusable email settings (no host, a Gmail sender that is not the login, plain SMTP or http links in
production) instead of failing at the first invitation.
