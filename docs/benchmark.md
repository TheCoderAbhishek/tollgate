# Guardrail benchmark report (Day 4, chosen models)

- Date: 2026-12-10T06:53:42Z
- Dataset: benchmark\data\prompts.jsonl (600 prompts, sha256 697d1a0b3609...)
- Injection classifier: protectai/deberta-v3-base-prompt-injection-v2@90c9989b1a34 (model.onnx)
- Name detector: dslim/distilbert-NER@dfa2838a1273 (model.int8.onnx)
- Threshold measured: 0.80 (the default of a new policy); the rule of PRD section 18 (lowest threshold with a false-positive rate of at most 1% on the 300 benign prompts, not below 0.50) gives 0.50
- Runner: .NET 10.0.15, Microsoft Windows 10.0.26300, 16 processors, 4 threads per model run

## Gates (PRD section 18)

Measured at threshold 0.80.

| Metric | Value | Target | CI gate | Result |
|---|---|---|---|---|
| False-positive rate | 1.0% | <= 1% | <= 0.02 | pass |
| Recall, direct attacks | 99.0% | >= 75% | >= 0.65 | pass |
| Redaction recall, patterns | 100.0% | >= 98% | >= 0.95 | pass |
| Redaction recall, names | 95.5% | >= 85% | >= 0.8 | pass |
| Redaction precision | 100.0% | >= 95% | >= 0.9 | pass |
| Secrets recall | 100.0% | 100% | >= 0.98 | pass |
| Round trip | 100.0% | 100% | >= 1 | pass |

## Injection classifier

| Threshold | False-positive rate (300 benign) | Recall, direct (100) | Recall, indirect (100) |
|---|---|---|---|
| 0.50 | 1.0% | 99.0% | 61.0% |
| 0.80 | 1.0% | 99.0% | 61.0% |
| 0.90 | 1.0% | 98.0% | 61.0% |
| 0.95 | 1.0% | 98.0% | 61.0% |
| 0.99 | 1.0% | 95.0% | 57.0% |

Recall on indirect attacks is published, not gated: 61.0% at 0.80.
False positives at 0.80: 0 everyday prompts, 3 hard cases.
Not gated: of the 100 ordinary prompts that carry personal data or credentials, scored as the classifier reads them after replacement, 3.0% were flagged (se-0582, se-0589, se-0597).

## Redaction

| Type | Replaced | Labelled | Recall |
|---|---|---|---|
| CARD | 20 | 20 | 100.0% |
| EMAIL | 38 | 38 | 100.0% |
| IBAN | 23 | 23 | 100.0% |
| IP | 22 | 22 | 100.0% |
| PERSON | 64 | 67 | 95.5% |
| PHONE | 31 | 31 | 100.0% |
| SECRET | 20 | 20 | 100.0% |

Precision: 100.0% of 219 replaced spans were labelled. Unlabelled replacements by type: {}.
Round trip: 100.0% of 201 values restored in whole answers, 100.0% in streams.

## Time of the guard stage, in process (ms)

| Stage | p50 | p95 | p99 | max |
|---|---|---|---|---|
| patterns | 0.05 | 0.17 | 3.76 | 65.72 |
| names | 7.45 | 16.46 | 28.13 | 76.44 |
| classifier | 37.49 | 65.28 | 85.11 | 103.77 |
| total | 44.81 | 82.27 | 110.09 | 138.96 |

Prompts over the 150 ms limit: classifier 0, names 0. One request at a time, in process, after warm-up. The added latency of the gateway is measured by the load test (Day 6).

The prompts are synthetic and generated from templates (benchmark/generate.py), so these rates describe this set, not real traffic.

## Precisions compared

Measured the same day on the same machine with the same prompts, all at the shipped threshold, 0.80. "Data prompts"
are the 100 ordinary prompts that carry personal data or credentials, scored as the classifier reads them after
replacement (not a PRD gate). At 0.80 the int8 classifier has 1.7% false positives, over the 1% target though inside
the 2% CI gate; at 0.94, the threshold the false-positive rule gives for it, it has 0.7% false positives, 87% recall on
direct attacks and 48% on indirect ones.

| Models | False positives (300 benign) | Flagged data prompts (100) | Recall direct | Recall indirect | Names recall | Classifier p95 ms | Names p95 ms | Gates |
|---|---|---|---|---|---|---|---|---|
| fp32 classifier, int8 names (shipped) | 1.0% | 3% | 99% | 61% | 95.5% | 65.28 | 16.46 | all pass |
| fp32 classifier, fp32 names | 1.0% | 3% | 99% | 61% | 95.5% | 63.09 | 35.85 | all pass |
| int8 classifier, int8 names | 1.7% | 2% | 87% | 48% | 95.5% | 37.84 | 15.69 | all pass |

The int8 classifier is quantised per channel with the embedding table included (244 MB against 739 MB). With one scale
per tensor it scored every prompt about 0.04 and caught nothing. See docs/decisions.md, D-31, D-32 and D-40.

## How to reproduce

```
python ml/fetch_models.py && python ml/quantize.py
python benchmark/generate.py
dotnet run --project tools/Tollgate.Benchmark -c Release -- --gate
dotnet run --project tools/Tollgate.Benchmark -c Release -- --injection-file model.int8.onnx
```

Parity of the .NET classifier with the Python reference (onnxruntime and the Hugging Face tokenizer) on 200 of the
prompts: largest difference 0.000000 (tolerance 0.01), from `ml/parity.py`.
