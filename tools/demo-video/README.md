# Demonstration video

Makes a narrated, captioned walkthrough of the console for publishing (LinkedIn and similar): 1920×1080, 30 fps,
H.264 and AAC in MP4, about 4 minutes. Every screen is the real console against the local compose stack with its
synthetic demonstration data; every API call shown is a real call and its real answer.

Windows only: the narration uses the built-in Windows voice (Microsoft Mark).

## What it needs

- The compose stack running with email written to files, which is the default `compose.yaml` (not `compose.secrets.yaml`,
  or the invitation scene sends a real email). The recorder reads the invitation from `artifacts/mail`.
- Fresh demonstration data. The recording creates keys, raises a budget, enforces the injection guardrail and
  activates an invited user, and it expects none of that to have happened yet. **A reset deletes every account,
  including real ones invited on this stack.**

  ```powershell
  docker compose run --rm --no-deps migrate reset-demo
  docker compose restart gateway
  ```

- Google Chrome, Node.js and the console's packages (`npm ci` in `console`), Python 3, PowerShell 7, and FFmpeg with
  libx264 and libass (`winget install Gyan.FFmpeg`; or set `FFMPEG_DIR` to its `bin` folder).

## Making it

```powershell
pwsh tools/demo-video/run.ps1
```

The video lands in `artifacts/video` (git-ignored); the working files in `artifacts/video/work`:

| File | Use |
|---|---|
| `tollgate-demo-1080p.mp4` | Captions burned in. Feeds play muted, so this is the one to post. |
| `tollgate-demo-1080p-no-captions.mp4` | The same without captions, to upload with the `.srt` instead. |
| `tollgate-demo.srt` | The captions. |

Reset the demonstration data again afterwards: the recording leaves its keys, budget and policy changes behind.

## How it fits together

1. **Narration** (`-Steps narration`). `narration.json` holds the script, one entry per scene. `{name}` marks the
   moment an action happens on screen (for example `{send}This request contains…`). `segments.py` cuts each scene
   into caption chunks of at most 88 characters; `speak.ps1` speaks each chunk on its own, because the voice's own
   bookmark times drift by 25–35% over a sentence; `assemble.py` trims the silences, joins the chunks with short pauses
   and writes `timing.json`: when each caption starts and ends, and when each action is due.
2. **Recording** (`-Steps record`). `record.mjs` drives the console in headless Chrome at 1440×810 with 4/3 pixel
   density, so frames come out at 1920×1080, and waits for each action's moment in the narration. It adds a cursor
   with click ripples, title and closing cards, a terminal panel for the API calls and a mail view for the
   invitation. Chrome's screencast frames are saved with their times.
3. **Build** (`-Steps build`). `build.py` turns the frames into 30 fps video, places each scene's narration at the
   moment the scene started, normalises the loudness to about −14 LUFS and burns in the captions.

To change the words, edit `narration.json` and run all three stages: the timing of every action follows the narration.
Names the voice gets wrong go in the alias list at the top of `speak.ps1` (it says "dot net ten" for ".NET 10").
