# Installs Earmark for the current user and adds a Start menu shortcut.
# Usage:  .\install.ps1          (from a release package, or after build.ps1)
#         .\install.ps1 -Dev     (developer mode: the shortcut starts Earmark with --dev)
param([switch]$Dev)
$ErrorActionPreference = 'Stop'

# The app's files: 'app' in a release package, 'publish' after build.ps1.
$source = @('app', 'publish') | ForEach-Object { Join-Path $PSScriptRoot $_ } |
    Where-Object { Test-Path (Join-Path $_ 'Earmark.exe') } | Select-Object -First 1
if (-not $source) { throw 'Earmark.exe not found next to this script (app\ or publish\) - run build.ps1 first.' }

$dest = Join-Path $env:LOCALAPPDATA 'Programs\Earmark'

if (Get-Process -Name Earmark -ErrorAction SilentlyContinue) {
    Write-Host 'Closing the running Earmark so it can be updated...' -ForegroundColor Yellow
    Get-Process -Name Earmark | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep -Seconds 3
    Get-Process -Name Earmark -ErrorAction SilentlyContinue | Stop-Process -Force
}

# Mirror the app folder (your login, settings, transcripts and models live in %LOCALAPPDATA%\Earmark, not here).
robocopy $source $dest /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copy to $dest failed (robocopy exit $LASTEXITCODE)." }
$exe = Join-Path $dest 'Earmark.exe'

$shortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Earmark.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exe
if ($Dev) {
    $shortcut.Arguments = '--dev'
    # (Also a marker file, so developer mode stays on however Earmark is started, e.g. from a pinned taskbar icon.)
    $data = Join-Path $env:LOCALAPPDATA 'Earmark'
    New-Item -ItemType Directory -Path $data -Force | Out-Null
    Set-Content -Path (Join-Path $data 'developer-mode') -Value 'Delete this file to turn developer mode off.'
}
$shortcut.WorkingDirectory = $dest
$shortcut.IconLocation = "$exe,0"
$shortcut.Description = 'Listen to your Audible library'
$shortcut.Save()

Write-Host "Installed to $dest" -ForegroundColor Green
if ($Dev) { Write-Host 'Developer mode is on for this shortcut (--dev).' -ForegroundColor DarkGray }
Write-Host 'Start menu: Earmark. To pin it: right-click its taskbar icon > Pin to taskbar.'

# Chapter recaps (optional) need an AI app on this PC: Claude Code or Codex. If neither is installed, Earmark offers
# to set one up the first time it starts (Recaps > AI app... does it any time later).
Write-Host 'Chapter recaps are optional: they need Claude Code or Codex. Earmark offers to set one up when it starts.'

if ($Dev) { Start-Process -FilePath $exe -ArgumentList '--dev' } else { Start-Process -FilePath $exe }
