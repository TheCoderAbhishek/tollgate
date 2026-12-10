# Narration with the built-in Windows voice. Each caption chunk is spoken on its own, so its length is exact (the
# voice's own bookmark times drift by 25-35%); scenes are assembled from the chunks afterwards.
# Usage: pwsh speak.ps1 -V <work dir>   (reads segments.json, writes audio\chunks\*.wav and chunks.json)
param([Parameter(Mandatory)][string]$V)
New-Item -ItemType Directory -Force (Join-Path $V "audio\chunks") | Out-Null
Add-Type -AssemblyName System.Speech
$aliases = [ordered]@{ ".NET 10" = "dot net ten"; "PostgreSQL" = "postgres Q L"; "Priya" = "Preeya" }
$scenes = Get-Content -Raw -Encoding utf8 (Join-Path $V "segments.json") | ConvertFrom-Json
$s = [System.Speech.Synthesis.SpeechSynthesizer]::new(); $s.SelectVoice("Microsoft Mark"); $s.Rate = -1
$plan = @()
foreach ($scene in $scenes) {
  $chunks = @()
  foreach ($seg in $scene.segments) {
    if ($null -ne $seg.cap) { $chunks += [pscustomobject]@{ text = ""; cues = [ordered]@{} } }
    elseif ($seg.cue) { $chunks[-1].cues[$seg.cue] = $chunks[-1].text.Length }
    else { $chunks[-1].text += $seg.text }
  }
  $i = 0
  foreach ($c in $chunks) {
    $pb = [System.Speech.Synthesis.PromptBuilder]::new(); $rest = $c.text.Trim()
    while ($rest) {
      $hit = $null
      foreach ($k in $aliases.Keys) { $j = $rest.IndexOf($k); if ($j -ge 0 -and ($null -eq $hit -or $j -lt $hit.i)) { $hit = @{ i = $j; k = $k } } }
      if ($null -eq $hit) { $pb.AppendText($rest); break }
      if ($hit.i -gt 0) { $pb.AppendText($rest.Substring(0, $hit.i)) }
      $pb.AppendTextWithAlias($hit.k, $aliases[$hit.k]); $rest = $rest.Substring($hit.i + $hit.k.Length)
    }
    $wav = Join-Path $V "audio\chunks\$($scene.id)-$i.wav"
    $s.SetOutputToWaveFile($wav); $s.Speak($pb); $s.SetOutputToNull()
    $plan += [pscustomobject]@{ scene = $scene.id; index = $i; wav = $wav; text = $c.text.Trim(); lead = $c.text.Length - $c.text.TrimStart().Length; cues = $c.cues }
    $i++
  }
}
$s.Dispose()
$plan | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $V "chunks.json")
"{0} chunks spoken" -f $plan.Count
