# Builds Earmark (self-contained, no .NET install needed to run) into .\publish
# Usage:  .\build.ps1                 (build only)
#         .\build.ps1 -Install        (build, install to %LOCALAPPDATA%\Programs\Earmark, add Start menu shortcut, launch)
#         .\build.ps1 -Install -Dev   (the same, with developer mode on: test remote, diagnostics, detailed log)
#         .\build.ps1 -Package        (build a release package: release\Earmark-<version>-win-x64.zip)
param([switch]$Install, [switch]$Dev, [switch]$Package)
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$project = Join-Path $root 'src\Earmark\Earmark.csproj'
$out = Join-Path $root 'publish'

# Target the newest stable .NET SDK installed (8 or later).
$sdks = @(& dotnet --list-sdks 2>$null) | Where-Object { $_ -and $_ -notmatch '-' }
if (-not $sdks) { throw 'No .NET SDK found. Install the .NET SDK (8 or newer): https://dotnet.microsoft.com/download' }
$major = ($sdks | ForEach-Object { [int](($_ -split '\.')[0]) } | Measure-Object -Maximum).Maximum
if ($major -lt 8) { throw ".NET 8 or newer SDK required (newest found: $major)." }
$tfm = "net$major.0-windows10.0.19041.0"
Write-Host "Building with .NET $major ($tfm)..." -ForegroundColor Cyan

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
# Stale restore output from an earlier build/TFM breaks the next one.
foreach ($dir in 'bin', 'obj') {
    $path = Join-Path $root "src\Earmark\$dir"
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}

# Folder publish (not single-file): Whisper's native runtime is probed from runtimes\ next to the exe.
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:EarmarkNet=$major `
    -p:DebugType=none `
    -o $out | Tee-Object -FilePath (Join-Path $root 'build.log')  # build.log: the same output, saved
if ($LASTEXITCODE -ne 0) { throw 'Build failed - see errors above (also saved in build.log).' }

Write-Host "Built $out\Earmark.exe" -ForegroundColor Green

if ($Package) {
    # A zip anyone can unpack and install from: app\ (the build), install.ps1, Install Earmark.cmd, README.md.
    [xml]$csproj = Get-Content $project
    $version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
    $release = Join-Path $root 'release'
    $stage = Join-Path $release "Earmark-$version"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item $out (Join-Path $stage 'app') -Recurse
    foreach ($file in 'install.ps1', 'Install Earmark.cmd', 'README.md') { Copy-Item (Join-Path $root $file) $stage }
    $zip = Join-Path $release "Earmark-$version-win-x64.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
    Remove-Item $stage -Recurse -Force
    Write-Host "Release package: $zip" -ForegroundColor Green
}

if ($Install) { & (Join-Path $root 'install.ps1') -Dev:$Dev }
