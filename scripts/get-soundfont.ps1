# SPDX-License-Identifier: GPL-3.0-or-later
# Downloads a free General MIDI SoundFont (FluidR3Mono_GM.sf3 / GeneralUser GS) into %AppData%\FretRun\soundfonts
# so MeltySynth can play backing tracks. SoundFonts are large binary assets and are not committed to Git.

$ErrorActionPreference = "Stop"

$destDir = Join-Path $env:APPDATA "FretRun\soundfonts"
New-Item -ItemType Directory -Force -Path $destDir | Out-Null

# MuseScore's GeneralUser GS (free for personal and open-source use; see bundled license text)
$zipUrl = "https://github.com/mrbumpy409/GeneralUser-GS/releases/download/v2.0.2/GeneralUser-GS-v2.0.2.zip"
$zipPath = Join-Path $destDir "GeneralUser-GS.zip"

Write-Host "Downloading GeneralUser GS SoundFont to $destDir ..."
Invoke-WebRequest -Uri $zipUrl -OutFile $zipPath

Write-Host "Extracting archive..."
Expand-Archive -Path $zipPath -DestinationPath $destDir -Force
Remove-Item $zipPath -Force

$sf2 = Get-ChildItem -Path $destDir -Recurse -Filter "*.sf2" | Select-Object -First 1
if ($sf2) {
    Write-Host ""
    Write-Host "SoundFont ready: $($sf2.FullName)" -ForegroundColor Green
    Write-Host "Paste this path into FretRun -> Настройки аудио -> Файл SoundFont (.sf2)."
} else {
    Write-Warning "Archive extracted, but no .sf2 file was found inside $destDir."
}
