#!/usr/bin/env python3
"""Checks that the gateway's classifier gives the scores of a Python reference on the same prompts.

    dotnet run --project tools/Tollgate.Benchmark -c Release -- --injection-file model.onnx --parity scores.json
    python ml/parity.py scores.json          # needs: pip install -r ml/requirements.txt

The .NET runner writes P(INJECTION) for 200 benchmark prompts. This script tokenises the same text with the Hugging Face
tokenizer of the model, splits it into the same windows (510 tokens plus the classification and separator tokens, an
overlap of 64, the first and last 4 windows when there are more than 8), runs the same ONNX file with onnxruntime and
takes the highest score of the windows. It fails when any score differs by more than the tolerance (default 0.01).
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

ROOT = Path(__file__).resolve().parent.parent


def windows(count: int, size: int, overlap: int) -> list[tuple[int, int]]:
    """The windows of the .NET runner (OnnxModel.Windows): start and length."""
    out, step, start = [], max(1, size - overlap), 0
    while count:
        length = min(size, count - start)
        out.append((start, length))
        if start + length >= count:
            break
        start += step
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("scores", type=Path, help="the file the .NET runner wrote with --parity")
    ap.add_argument("--model", type=Path, default=ROOT / "models" / "injection" / "model.onnx")
    ap.add_argument("--data", type=Path, default=ROOT / "benchmark" / "data" / "prompts.jsonl")
    ap.add_argument("--tolerance", type=float, default=0.01)
    args = ap.parse_args()

    dotnet = json.loads(args.scores.read_text(encoding="utf-8"))
    prompts = {p["id"]: p for p in map(json.loads, args.data.read_text(encoding="utf-8").splitlines()) if p["id"] in dotnet}
    tokenizer = Tokenizer.from_file(str(args.model.parent / "tokenizer.json"))
    config = json.loads((args.model.parent / "config.json").read_text(encoding="utf-8"))
    label = next(int(i) for i, name in config["id2label"].items() if name.upper() == "INJECTION")
    cls, sep = tokenizer.token_to_id("[CLS]"), tokenizer.token_to_id("[SEP]")
    session = ort.InferenceSession(str(args.model), providers=["CPUExecutionProvider"])

    worst, failures = 0.0, []
    for pid, expected in dotnet.items():
        text = "\n\n".join(m["content"] for m in prompts[pid]["messages"] if m["role"] in ("user", "tool"))
        ids = tokenizer.encode(text, add_special_tokens=False).ids
        chosen = windows(len(ids), 510, 64)
        if len(chosen) > 8:
            chosen = chosen[:4] + chosen[-4:]
        score = 0.0
        for start, length in chosen:
            window = np.array([[cls, *ids[start:start + length], sep]], dtype=np.int64)
            logits = session.run(None, {"input_ids": window, "attention_mask": np.ones_like(window)})[0][0]
            p = np.exp(logits - logits.max())
            score = max(score, float(p[label] / p.sum()))
        diff = abs(score - expected)
        worst = max(worst, diff)
        if diff > args.tolerance:
            failures.append(f"{pid}: python {score:.4f}, .NET {expected:.4f}")
    print(f"{len(dotnet)} prompts, largest difference {worst:.6f} (tolerance {args.tolerance})")
    for f in failures:
        print("  " + f)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
