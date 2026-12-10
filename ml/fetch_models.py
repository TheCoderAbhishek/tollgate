#!/usr/bin/env python3
"""Downloads the two guardrail models from Hugging Face at pinned revisions and verifies every file.

    python ml/fetch_models.py                # into models/ (git-ignored)
    python ml/fetch_models.py --out D:/models

Model files are pinned by revision and checksum (PRD section 14, model management): large files are checked against
their SHA-256 (the Git LFS object id), small files against their Git blob id. A file that does not match is deleted
and the script fails. Interrupted downloads resume. Only the Python standard library is used.

After fetching, ml/quantize.py writes the int8 models the gateway loads, and ml/parity.py compares .NET and Python.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

MODELS = {
    # Injection classifier (FR-GR-06). DeBERTa-v3-base fine-tuned by Protect AI; labels SAFE / INJECTION.
    "injection": {
        "repo": "protectai/deberta-v3-base-prompt-injection-v2",
        "revision": "90c9989b1a342275dd0d1a95aad283c04e075671",
        "licence": "Apache-2.0",
        "files": {
            "onnx/model.onnx": ("sha256", "f0ea7f239f765aedbde7c9e163a7cb38a79c5b8853d3f76db5152172047b228c", 738563188),
            "onnx/spm.model": ("sha256", "c679fbf93643d19aab7ee10c0b99e460bdbc02fedf34b92b05af343b4af586fd", 2464616),
            "onnx/config.json": ("git", "3366690a064655366dd7dd57f9b3cf1e8ba8e78f", 1014),
            "onnx/tokenizer.json": ("git", "00c50710453478105265c838bfb3bad69b410891", 8648886),
            "onnx/tokenizer_config.json": ("git", "7a76cf2e0d2a72e3baf09096c657dc5d977b04ec", 1392),
            "onnx/special_tokens_map.json": ("git", "83fb22de184abab1b193b1f6001e3015e865e50b", 970),
            "onnx/added_tokens.json": ("git", "8ee2b3623dc526b123cde0aaa401755b82299af2", 23),
            "LICENSE": ("git", "2bb9ad240fa04c8cf706a4901c4807878e90c2dc", 10172),
        },
    },
    # Name detector (FR-GR-03). DistilBERT fine-tuned on CoNLL-2003; labels O, B-/I-PER, ORG, LOC, MISC.
    "names": {
        "repo": "dslim/distilbert-NER",
        "revision": "dfa2838a127384aabb82ed7719e16dab84c42a2a",
        "licence": "Apache-2.0 (model card)",
        "files": {
            "onnx/model.onnx": ("sha256", "4440f9fc64cd28ac75d83a38d89716f25947799640cd0e5f1f9f6e57b9c14160", 260926482),
            "onnx/vocab.txt": ("git", "2ea941cc79a6f3d7985ca6991ef4f67dad62af04", 213450),
            "onnx/config.json": ("git", "2da8f32b7d5b464ed0f9e3ddb30c71e06b6bf6a4", 925),
            "onnx/tokenizer.json": ("git", "de7ac9b6bda3ed337df237120512a771c1c3f519", 669021),
            "onnx/tokenizer_config.json": ("git", "e709285648f59a5ed96a549120a1791bc4e1105d", 1305),
            "onnx/special_tokens_map.json": ("git", "9bbecc17cabbcbd3112c14d6982b51403b264bfa", 695),
            "README.md": ("git", "0cc2db5b71a5d708b3c185de175c3f2ad10e34e6", 6170),
        },
    },
}


def digest(path: Path, kind: str) -> str:
    h = hashlib.sha256() if kind == "sha256" else hashlib.sha1(f"blob {path.stat().st_size}\0".encode())
    with path.open("rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def download(url: str, target: Path, size: int) -> None:
    part = target.with_suffix(target.suffix + ".part")
    for attempt in range(1, 21):
        have = part.stat().st_size if part.exists() else 0
        if have >= size:
            break
        request = urllib.request.Request(url, headers={"User-Agent": "tollgate-fetch-models/1.0", "Range": f"bytes={have}-"})
        try:
            with urllib.request.urlopen(request, timeout=60) as response, part.open("ab" if have else "wb") as out:
                if have and response.status != 206:  # the server ignored the range: start again
                    out.truncate(0)
                while block := response.read(1 << 20):
                    out.write(block)
        except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
            print(f"    attempt {attempt}: {e}; resuming", flush=True)
            time.sleep(min(30, 2 * attempt))
    part.replace(target)


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--out", type=Path, default=Path(__file__).resolve().parent.parent / "models")
    ap.add_argument("--only", choices=sorted(MODELS), help="fetch one model only")
    args = ap.parse_args()

    failed = False
    for name, model in MODELS.items():
        if args.only and name != args.only:
            continue
        folder = args.out / name
        print(f"{name}: {model['repo']} @ {model['revision'][:12]} ({model['licence']})", flush=True)
        for rel, (kind, expected, size) in model["files"].items():
            target = folder / Path(rel).name
            target.parent.mkdir(parents=True, exist_ok=True)
            if not (target.exists() and target.stat().st_size == size and digest(target, kind) == expected):
                url = f"https://huggingface.co/{model['repo']}/resolve/{model['revision']}/{rel}"
                print(f"  {rel} ({size / 1e6:.1f} MB)", flush=True)
                download(url, target, size)
            actual = digest(target, kind)
            if actual != expected:
                print(f"  {rel}: checksum mismatch ({actual}), file deleted", file=sys.stderr)
                target.unlink()
                failed = True
        (folder / "source.json").write_text(json.dumps(
            {"repo": model["repo"], "revision": model["revision"], "licence": model["licence"],
             "files": {Path(r).name: {"kind": k, "checksum": c, "size": s} for r, (k, c, s) in model["files"].items()}},
            indent=2) + "\n", encoding="utf-8")
        print(f"  verified in {folder}", flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
