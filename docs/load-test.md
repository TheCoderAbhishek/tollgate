# Load test

Measured on 2026-12-10 with `tools/Tollgate.LoadTest`, following PRD section 18.5. Method and choices: D-48 to D-50 in
[decisions.md](decisions.md). The raw reports are written to `benchmark/reports/load-*.json`.

## Set-up

- The compose stack with `deploy/compose.load.yaml`: the gateway limited to **1 processor and 2 GiB**, like the planned
  deployment; PostgreSQL 17 and the simulated provider without limits. Both guardrail models loaded.
- Docker Desktop on Windows 11 (WSL 2), on a laptop. The client runs on the same machine, outside Docker.
- Profile: a 60 s ramp to **100 requests a second**, held **300 s**; one request in five streamed; prompts of about
  **512 tokens** (about 2,048 characters of ordinary business text, with an e-mail address and a phone number, after a short system
  message); model
  `chat-default`; the simulated provider answers after a fixed 50 ms and streams a chunk every 20 ms.
- Limits of the `default` policy raised for the test (100,000 requests a minute) and put back afterwards.
- **Added latency** is what the client measured minus the provider's fixed time: total minus 50 ms; for streams, the
  first byte minus 50 ms and each gap between chunks minus 20 ms. Only the 300 s held part counts.
- The baseline run `direct` sends the same requests straight to the simulated provider. Its "added" latency is what
  Docker's port forwarding and the client cost on this machine, with no gateway at all.

## Results

| Run | Guardrails | Requests | Errors | Added p50 / p95 / p99 ms | Stream first byte p95 ms | Per chunk p95 ms | Gateway CPU avg / max | Memory max |
|---|---|---|---|---|---|---|---|---|
| direct | (no gateway) | 30,000 | 0 | 4.3 / 7.1 / 9.7 | 7.0 | 2.7 | – | – |
| off | none | 30,001 | 0 | 5.8 / 9.4 / 14.8 | 9.1 | 2.9 | 26% / 70% | 1,348 MiB |
| patterns | credentials, personal data by pattern | 29,999 | 0 | 6.3 / 9.9 / 16.2 | 9.9 | 2.9 | 29% / 61% | 1,356 MiB |
| all | patterns, names model, injection classifier | 30,001 | 0 | 470.2 / 526.4 / 589.8 | 526.8 | 65.3 | 100% / 107% | 1,502 MiB |

All four runs held 100 requests a second for the whole 300 s. In the `all` run every request recorded a guardrail
failure: the classifier and the name model missed their 150 ms limits and, as the policy says (`fail open`), the
request went on unchecked.

The memory figure includes both models, which the gateway loads in every run, whatever the policy says.

## Against the requirements

| Requirement | Target | Measured | Result |
|---|---|---|---|
| NFR-01 added latency, guardrails off | p50 ≤ 5 ms, p95 ≤ 20 ms | 5.8 / 9.4 ms; 1.5 / 2.3 ms above the baseline | p95 met. p50 met once Docker's own 4.3 ms is taken off; not met as measured. |
| PR gate, pattern guardrails | p95 ≤ 30 ms | 9.9 ms | Met. |
| NFR-03 streaming | first byte ≤ 20 ms, each chunk ≤ 5 ms | 9.9 ms and 2.9 ms (patterns) | Met without the models; not met with them (527 ms, 65 ms). |
| NFR-04 throughput | 100 a second, under 1% errors | 100 a second, 0 errors, in every run | Met. |
| NFR-02 classifier | p95 ≤ 150 ms on 512 tokens, 1 processor | about 2,300 ms (fp32), 930 ms (int8) per call | **Not met.** |
| Gate with the classifier | p95 ≤ 250 ms | 526 ms, all requests unchecked | **Not met.** |

## The classifier

The injection classifier is DeBERTa-v3-base (184 million parameters). Time for one call, measured in process on this
machine with the number of processors limited as shown:

| Prompt | 1 processor | 2 processors | 4 processors |
|---|---|---|---|
| 64 characters (the demonstration's attack) | 107 ms | 66 ms | 67 ms |
| 128 characters | 159 ms | 93 ms | 70 ms |
| 256 characters | 237 ms (int8: 147 ms) | 147 ms (int8: 63 ms) | 100 ms |
| 1,024 characters | 1,002 ms (int8: 772 ms) | 732 ms (int8: 202 ms) | 412 ms |
| 2,048 characters, about 512 tokens | 2,252 ms (int8: 927 ms) | 1,631 ms (int8: 501 ms) | 908 ms |

No CPU configuration meets NFR-02 for 512 tokens. What follows from it:

- **On one processor the classifier cannot protect anything.** At 100 a second the processor is saturated and every
  call times out. Even alone, a prompt of 128 characters misses 150 ms.
- **Two processors serve the demonstration.** Short prompts at a few requests a minute stay well inside the limit, so
  the attack in the scripted demonstration is blocked. This is the deployment default (D-50).
- **For production traffic** the options are a smaller or distilled classifier, a GPU, scoring only the last user turn
  (most prompts are then short), or running the classifier in shadow, outside the request path. Each needs the
  benchmark (`docs/benchmark.md`) run again before it is chosen.

## How to run it

```
docker compose -p tollgate-load -f compose.yaml -f deploy/compose.load.yaml up --build --wait
dotnet run --project tools/Tollgate.LoadTest -c Release -- --run off --container tollgate-load-gateway-1
dotnet run --project tools/Tollgate.LoadTest -c Release -- --run patterns --container tollgate-load-gateway-1
dotnet run --project tools/Tollgate.LoadTest -c Release -- --run all --container tollgate-load-gateway-1
dotnet run --project tools/Tollgate.LoadTest -c Release -- --run direct
docker compose -p tollgate-load down -v
```

Each full run takes about 6 minutes. `--short` runs the CI profile (20 a second, 30 s); `--gate-p95-ms` makes the run
fail above that added p95. An unknown option prints the list of options. The load stack uses ports 8090, 8091 and 5434, like the
ordinary compose stack, so only one of them can run at a time.
