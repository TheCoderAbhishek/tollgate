"""Finds ffmpeg.exe and ffprobe.exe: FFMPEG_DIR, then PATH, then the winget install of Gyan.FFmpeg."""
import glob, os, shutil

def ffmpeg_dir() -> str:
    if os.environ.get("FFMPEG_DIR"):
        return os.environ["FFMPEG_DIR"]
    found = shutil.which("ffmpeg")
    if found:
        return os.path.dirname(found)
    local = os.environ.get("LOCALAPPDATA", "")
    for d in sorted(glob.glob(os.path.join(local, "Microsoft", "WinGet", "Packages", "Gyan.FFmpeg*", "ffmpeg-*", "bin")), reverse=True):
        if os.path.exists(os.path.join(d, "ffmpeg.exe")):
            return d
    raise SystemExit("FFmpeg not found: install it (winget install Gyan.FFmpeg) or set FFMPEG_DIR to its bin folder.")

def tools():
    d = ffmpeg_dir()
    exe = lambda n: os.path.join(d, n + (".exe" if os.name == "nt" else ""))
    return exe("ffmpeg"), exe("ffprobe")
