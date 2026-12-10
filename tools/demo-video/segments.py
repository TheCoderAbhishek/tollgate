# Splits each scene of narration.json into caption chunks and action cues ({name}). Usage: python segments.py <work dir>
import json, re, sys, os
V = sys.argv[1]
HERE = os.path.dirname(os.path.abspath(__file__))
MAX = 88
def split_long(s):
    if len(s) <= MAX: return [s]
    best = None
    for m in re.finditer(r"(, |: |; )", s):
        cut = m.end(); score = abs(cut - len(s) / 2)
        if 12 < cut < len(s) - 12 and (best is None or score < best[0]): best = (score, cut)
    if best is None: return [s]
    return split_long(s[:best[1]].rstrip()) + split_long(s[best[1]:])
out = []
for scene in json.load(open(os.path.join(HERE, "narration.json"), encoding="utf-8")):
    segs, cap = [], 0
    # sentences: end at . ? ! followed by a space (". NET" never occurs after a space)
    for sentence in re.split(r"(?<=[.?!])\s+", scene["text"]):
        for chunk in split_long(sentence):
            segs.append({"cap": cap}); cap += 1
            for part in re.split(r"(\{\w+\})", chunk):
                if not part: continue
                m = re.fullmatch(r"\{(\w+)\}", part)
                segs.append({"cue": m.group(1)} if m else {"text": part})
    out.append({"id": scene["id"], "segments": segs})
json.dump(out, open(os.path.join(V, "segments.json"), "w", encoding="utf-8"), indent=1)
for s in out:
    caps = [];
    for x in s["segments"]:
        if "cap" in x: caps.append("")
        elif "text" in x: caps[-1] += x["text"]
    print(s["id"], [len(c) for c in caps])
