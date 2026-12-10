# Joins the spoken chunks into one WAV per scene and writes timing.json: caption spans and action cues, in seconds.
# Usage: python assemble.py <work dir>
import json, os, re, subprocess, sys
from ffmpeg_path import tools
V = sys.argv[1]
ffmpeg, ffprobe = tools()
def speech_span(wav):
    dur = float(subprocess.run([ffprobe, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", wav], capture_output=True, text=True).stdout)
    log = subprocess.run([ffmpeg, "-hide_banner", "-i", wav, "-af", "silencedetect=noise=-45dB:d=0.04", "-f", "null", "-"], capture_output=True, text=True).stderr
    starts = [float(x) for x in re.findall(r"silence_start: ([\d.]+)", log)]; ends = [float(x) for x in re.findall(r"silence_end: ([\d.]+)", log)]
    s0 = ends[0] if starts and starts[0] < 0.01 and ends else 0.0
    s1 = starts[-1] if starts and (len(ends) < len(starts) or ends[-1] >= dur - 0.01) and starts[-1] > s0 else dur
    return max(0.0, s0 - 0.03), min(dur, s1 + 0.06)
chunks = json.load(open(os.path.join(V, "chunks.json"), encoding="utf-8-sig"))
scenes = {}
for c in chunks: scenes.setdefault(c["scene"], []).append(c)
timing = []
for sid, cs in scenes.items():
    t, caps, cues, parts = 0.0, [], {}, []
    for k, c in enumerate(cs):
        c["wav"] = os.path.join(V, "audio", "chunks", f"{c['scene']}-{c['index']}.wav")
        a, b = speech_span(c["wav"]); length = b - a
        gap = 0.0 if k == len(cs) - 1 else (0.42 if re.search(r"[.?!]$", c["text"]) else 0.16)
        caps.append({"t": round(t, 3), "end": round(t + length, 3), "text": c["text"]})
        for name, pos in (c["cues"] or {}).items():
            frac = min(max((pos - c["lead"]) / max(len(c["text"]), 1), 0), 1)
            cues[name] = round(t + frac * length, 3)
        parts.append((c["wav"], a, b, gap)); t += length + gap
    inputs, filters = [], []
    for i, (w, a, b, gap) in enumerate(parts):
        inputs += ["-i", w]
        filters.append(f"[{i}:a]atrim={a:.3f}:{b:.3f},asetpts=PTS-STARTPTS,aresample=48000,apad=pad_dur={gap:.3f}[p{i}]")
    graph = ";".join(filters) + ";" + "".join(f"[p{i}]" for i in range(len(parts))) + f"concat=n={len(parts)}:v=0:a=1[out]"
    out = os.path.join(V, "audio", sid + ".wav")
    subprocess.run([ffmpeg, "-y", "-v", "error", *inputs, "-filter_complex", graph, "-map", "[out]", "-ac", "1", "-ar", "48000", out], check=True)
    timing.append({"id": sid, "duration": round(t, 3), "captions": caps, "cues": cues})
    print(f"{sid:<10} {t:5.1f} s  " + " ".join(f"{n}@{v:.1f}" for n, v in cues.items()))
json.dump(timing, open(os.path.join(V, "timing.json"), "w", encoding="utf-8"), indent=1)
print(f"total narration {sum(x['duration'] for x in timing):.0f} s")
