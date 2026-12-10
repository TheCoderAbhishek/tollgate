# Builds the LinkedIn video: frames at 30 fps, narration placed at each scene's start, captions burned in (and as .srt).
# Usage: python build.py <work dir> <output dir>
import json, os, subprocess, sys
from ffmpeg_path import tools
V, OUT = sys.argv[1], sys.argv[2]
os.makedirs(OUT, exist_ok=True)
ffmpeg = tools()[0]
rec = json.load(open(os.path.join(V, "recording.json")))
timing = {s["id"]: s for s in json.load(open(os.path.join(V, "timing.json"), encoding="utf-8"))}
frames, total = rec["frames"], rec["total"]

# 1. frames -> concat list (each frame shown until the next one arrives)
with open(os.path.join(V, "frames.txt"), "w") as f:
    for i, fr in enumerate(frames):
        start = 0.0 if i == 0 else fr["t"]
        end = frames[i + 1]["t"] if i + 1 < len(frames) else total
        f.write(f"file 'frames/{fr['file']}'\nduration {max(end - start, 0.001):.4f}\n")
    f.write(f"file 'frames/{frames[-1]['file']}'\n")

# 2. captions
cues = []
for sc in rec["scenes"]:
    for c in timing[sc["id"]]["captions"]:
        cues.append([sc["t0"] + c["t"], sc["t0"] + c["end"] + 0.35, c["text"]])
for a, b in zip(cues, cues[1:]): a[1] = min(a[1], b[0] - 0.05)
def ts(t, sep): h, r = divmod(t, 3600); m, s = divmod(r, 60); return f"{int(h):d}:{int(m):02d}:{s:05.2f}" if sep == "ass" else f"{int(h):02d}:{int(m):02d}:{int(s):02d},{int(round((s % 1) * 1000)) % 1000:03d}"
ass = ["[Script Info]", "ScriptType: v4.00+", "PlayResX: 1920", "PlayResY: 1080", "WrapStyle: 0", "",
       "[V4+ Styles]", "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
       "Style: Cap,Segoe UI Semibold,44,&H00FFFFFF,&H00FFFFFF,&H64101828,&H64101828,0,0,0,0,100,100,0,0,3,14,0,2,300,300,46,1", "",
       "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text"]
srt = []
for i, (a, b, text) in enumerate(cues, 1):
    ass.append(f"Dialogue: 0,{ts(a,'ass')},{ts(b,'ass')},Cap,,0,0,0,,{text}")
    srt += [str(i), f"{ts(a,'srt')} --> {ts(b,'srt')}", text, ""]
open(os.path.join(V, "captions.ass"), "w", encoding="utf-8").write("\n".join(ass) + "\n")
open(os.path.join(OUT, "tollgate-demo.srt"), "w", encoding="utf-8").write("\n".join(srt))

# 3. narration track
inputs, parts = [], []
for k, sc in enumerate(rec["scenes"]):
    inputs += ["-i", os.path.join(V, "audio", sc["id"] + ".wav")]
    ms = int(round(sc["t0"] * 1000)); parts.append(f"[{k + 1}:a]adelay={ms}:all=1[a{k}]")
n = len(rec["scenes"])
audio = ";".join(parts) + ";" + "".join(f"[a{k}]" for k in range(n)) + f"amix=inputs={n}:normalize=0:duration=longest,apad,atrim=0:{total:.3f},loudnorm=I=-14:TP=-1.5:LRA=11,aresample=48000,afade=t=out:st={total-1.2:.2f}:d=1.2[a]"
def render(name, captions):
    vf = f"fps=30,{'ass=captions.ass,' if captions else ''}fade=t=in:st=0:d=0.5,fade=t=out:st={total-1.2:.2f}:d=1.2,format=yuv420p"
    cmd = [ffmpeg, "-y", "-v", "error", "-f", "concat", "-safe", "0", "-i", "frames.txt", *inputs,
           "-filter_complex", f"[0:v]{vf}[v];{audio}", "-map", "[v]", "-map", "[a]",
           "-c:v", "libx264", "-preset", "slow", "-crf", "18", "-profile:v", "high", "-level", "4.2", "-r", "30", "-g", "60",
           "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-movflags", "+faststart", "-t", f"{total:.3f}", os.path.join(OUT, name)]
    subprocess.run(cmd, check=True, cwd=V)
render("tollgate-demo-1080p.mp4", True)
render("tollgate-demo-1080p-no-captions.mp4", False)
print(f"{len(cues)} captions, {total:.1f} s")
