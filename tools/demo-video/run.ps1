# Makes the narrated, captioned walkthrough video. See README.md in this folder.
#   pwsh tools/demo-video/run.ps1                      # all three stages
#   pwsh tools/demo-video/run.ps1 -Steps narration     # only regenerate the voice after editing narration.json
param(
  [ValidateSet("narration", "record", "build")][string[]]$Steps = @("narration", "record", "build"),
  [string]$Work,
  [string]$Out,
  [string]$Url = "http://localhost:8090"
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $here "..\..")).Path
if (-not $Out) { $Out = Join-Path $repo "artifacts\video" }
if (-not $Work) { $Work = Join-Path $Out "work" }
New-Item -ItemType Directory -Force $Work, $Out | Out-Null

function Invoke-Step([string]$what, [scriptblock]$run) {
  Write-Host "`n== $what" -ForegroundColor Cyan
  & $run
  if ($LASTEXITCODE) { throw "$what failed (exit $LASTEXITCODE)" }
}

if ($Steps -contains "narration") {
  Invoke-Step "Split the narration into caption chunks and cues" { python (Join-Path $here "segments.py") $Work }
  Invoke-Step "Speak each chunk with the Windows voice" { pwsh -NoProfile -File (Join-Path $here "speak.ps1") -V $Work }
  Invoke-Step "Assemble the scenes and their timings" { python (Join-Path $here "assemble.py") $Work }
}

if ($Steps -contains "record") {
  try { $ready = Invoke-RestMethod "$Url/health/ready" -TimeoutSec 5 } catch { $ready = $null }
  if ("$ready" -notmatch "Healthy") { throw "The gateway at $Url is not ready. Start the compose stack and reset the demonstration data first (README.md)." }
  $env:TOLLGATE_URL = $Url
  Push-Location (Join-Path $repo "console")
  try { Invoke-Step "Record the walkthrough (about 4 minutes)" { node (Join-Path $here "record.mjs") $Work } }
  finally { Pop-Location }
}

if ($Steps -contains "build") {
  Invoke-Step "Build the MP4s and captions" { python (Join-Path $here "build.py") $Work $Out }
  Write-Host "`nDone: $Out" -ForegroundColor Green
}
