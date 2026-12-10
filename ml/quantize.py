#!/usr/bin/env python3
"""Writes int8 versions of the guardrail models: models/<name>/model.int8.onnx.

    python ml/quantize.py            # both models (needs: pip install -r ml/requirements.txt)

Dynamic quantisation stores the weights of matrix multiplications and the embedding tables as 8-bit integers, with a
scale per output channel, and computes activations at run time. The files are about a quarter of the size and run faster on a CPU; the benchmark measures whether the scores
change enough to matter. The output is deterministic for a given input file and onnxruntime version.
"""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

from onnxruntime.quantization import QuantType, quantize_dynamic


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--models", type=Path, default=Path(__file__).resolve().parent.parent / "models")
    args = ap.parse_args()
    for name in ("injection", "names"):
        source = args.models / name / "model.onnx"
        target = args.models / name / "model.int8.onnx"
        if not source.exists():
            print(f"{name}: {source} is missing; run ml/fetch_models.py first", file=sys.stderr)
            return 1
        # Per-channel scales are required: with one scale per tensor the DeBERTa classifier scores every prompt about
        # 0.04 (it no longer separates attacks from benign text). Gather quantises the embedding table, most of the file.
        quantize_dynamic(str(source), str(target), weight_type=QuantType.QInt8, per_channel=True,
                         op_types_to_quantize=["MatMul", "Gather"])
        print(f"{name}: {target.stat().st_size / 1e6:.1f} MB, sha256 {sha256(target)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
