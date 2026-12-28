<#
.SYNOPSIS
  Builds StatusDock release artifacts: installer (Setup.exe), portable single-file exe and Velopack update feed,
  for win-x64 and (optionally) win-arm64. Everything is self-contained - target PCs need no .NET installation.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File build/build-release.ps1
  powershell -ExecutionPolicy Bypass -File build/build-release.ps1 -Version 0.2.1 -Runtimes win-x64
#>
param(
    [string]$Version = "0.2.1",
    [string[]]$Runtimes = @("win-x64", "win-arm64"),
    [switch]$SkipTests
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$artifacts = Join-Path $root "artifacts"
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $artifacts, $dist | Out-Null

# Native AOT linking needs vswhere on PATH (Visual Studio Build Tools with the C++ workload).
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (Test-Path $vsInstaller) { $env:PATH = "$env:PATH;$vsInstaller" }

function Invoke-Step([string]$name, [scriptblock]$block) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $block
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE)" }
}

if (-not $SkipTests) {
    Invoke-Step "Unit tests" { dotnet test tests/StatusDock.Core.Tests -c Release --nologo }
}

Invoke-Step "Restore local tools (vpk)" { dotnet tool restore }

foreach ($rid in $Runtimes) {
    $arch = $rid.Split('-')[1]
    $bridgeOut = Join-Path $artifacts "bridge-$arch"
    $appOut = Join-Path $artifacts "publish-$arch"
    $portableOut = Join-Path $artifacts "portable-$arch"
    $releaseOut = Join-Path $artifacts "releases-$arch"
    Remove-Item -Recurse -Force $bridgeOut, $appOut, $portableOut, $releaseOut -ErrorAction SilentlyContinue

    Invoke-Step "Bridge ($rid)" {
        dotnet publish src/StatusDock.Bridge -c Release -r $rid -o $bridgeOut --nologo "-p:Version=$Version"
    }
    $bridgeDir = ($bridgeOut + "\").Replace('\', '/')

    Invoke-Step "App ($rid, installer layout)" {
        dotnet publish src/StatusDock.App -c Release -r $rid --self-contained true -o $appOut --nologo `
            "-p:Version=$Version" "-p:BridgeDir=$bridgeDir"
    }

    Invoke-Step "Installer + update feed ($rid)" {
        dotnet vpk pack --packId StatusDock --packVersion $Version --packDir $appOut --mainExe StatusDock.exe `
            --packTitle StatusDock --packAuthors "StatusDock" --icon src/StatusDock.App/Assets/StatusDock.ico `
            --runtime $rid --channel $rid --outputDir $releaseOut --delta None
    }

    Invoke-Step "Portable single-file exe ($rid)" {
        dotnet publish src/StatusDock.App -c Release -r $rid --self-contained true -o $portableOut --nologo `
            "-p:Version=$Version" "-p:BridgeDir=$bridgeDir" -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false
    }

    $suffix = if ($arch -eq "x64") { "" } else { "-$arch" }
    Copy-Item (Get-ChildItem $releaseOut -Filter "*-Setup.exe" | Select-Object -First 1).FullName (Join-Path $dist "StatusDock-Setup$suffix.exe") -Force
    Copy-Item (Join-Path $portableOut "StatusDock.exe") (Join-Path $dist "StatusDock-Portable$suffix.exe") -Force
    $feed = Join-Path $dist "update-feed\$rid"
    New-Item -ItemType Directory -Force $feed | Out-Null
    Get-ChildItem $releaseOut -File | Where-Object { $_.Name -notlike "*-Setup.exe" -and $_.Name -notlike "*Portable.zip" } |
        ForEach-Object { Copy-Item $_.FullName $feed -Force }
}

Write-Host "`nArtifacts in $dist" -ForegroundColor Green
Get-ChildItem $dist -Recurse -File | Select-Object @{n = 'File'; e = { $_.FullName.Substring($dist.Length + 1) } }, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
$sums = Get-ChildItem $dist -File -Filter *.exe | ForEach-Object {
    $h = Get-FileHash $_.FullName -Algorithm SHA256
    "{0}  {1}" -f $h.Hash.ToLower(), $_.Name
}
[IO.File]::WriteAllText((Join-Path $dist "SHA256SUMS.txt"), ($sums -join "`n") + "`n") # LF, so "sha256sum -c" works too

