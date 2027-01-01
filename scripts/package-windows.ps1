# Publishes Argonaut and packs it into a Velopack release for Windows: an .msi installer
# and a .nupkg update payload (see docs/velopack-auto-update-plan.md). `vpk pack` handles the
# Squirrel-style install layout itself; there is no hand-assembly step like macOS's .app bundle.
#
# The installer people get is the .msi. vpk also writes a Setup.exe, which is not attached to
# releases: it is a small unsigned program that unpacks another, and Defender's machine learning
# has taken it for a trojan (Wacatac.B!ml) where it passes the .msi and the app itself. Installed
# either way, the app updates itself alike. Per user, so installing needs no administrator and the
# app lands where Setup.exe puts it.
#
# Usage: scripts/package-windows.ps1 [-Rid win-x64] [-Version 1.4.0]
#   Version must be a clean SemVer (e.g. 1.4.0, no leading 'v') when packing for release;
#   omitted (or during local/dev runs) it defaults to 0.0.1. Velopack's AutoApplyOnStartup
#   (silently swapping in the highest-versioned .nupkg from its local package cache on launch)
#   is disabled in Program.cs, so a low, stable local version here is safe - it won't get
#   clobbered by a higher-versioned package left in that cache by an earlier local run.

param(
    [string]$Rid = "win-x64",
    [string]$RawVersion = ""
)

$ErrorActionPreference = "Stop"

$AppName = "Argonaut"
$Configuration = "Release"
$RootDir = (Resolve-Path "$PSScriptRoot/..").Path
$Project = Join-Path $RootDir "Argonaut/Argonaut.csproj"
$PublishDir = Join-Path $RootDir "Argonaut/bin/$Configuration/net11.0/$Rid/publish"
$DistDir = Join-Path $RootDir "dist"
$VelopackOutDir = Join-Path $DistDir "velopack"

if ([string]::IsNullOrEmpty($RawVersion)) {
    $PackVersion = "0.0.1"
} else {
    $PackVersion = $RawVersion -replace '^v', ''
    if ($PackVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
        Write-Error "version '$RawVersion' is not a clean SemVer tag (expected vX.Y.Z). Velopack needs a parseable version per package - retag the release as vX.Y.Z."
        exit 1
    }
}

# vpk must match the Velopack package in Argonaut.csproj: it supplies the updater the app's own
# Velopack code launches. A machine holding another version is moved to this one, not trusted.
$VpkVersion = "1.2.161"
$env:PATH = "$env:PATH;$env:USERPROFILE\.dotnet\tools"
$installedVpk = (dotnet tool list --global | Where-Object { $_ -match '^vpk\s' } | ForEach-Object { ($_ -split '\s+')[1] })
if (-not $installedVpk) {
    Write-Host "Installing vpk $VpkVersion..."
    dotnet tool install --global vpk --version $VpkVersion
} elseif ($installedVpk -ne $VpkVersion) {
    Write-Host "Moving vpk from $installedVpk to $VpkVersion..."
    dotnet tool update --global vpk --version $VpkVersion --allow-downgrade
}

Write-Host "Publishing $AppName for $Rid ($Configuration)..."
if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
dotnet publish $Project `
    -c $Configuration `
    -r $Rid `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:InformationalVersion=$PackVersion

Write-Host "Packing Velopack release $PackVersion for $Rid..."
if (Test-Path $VelopackOutDir) { Remove-Item $VelopackOutDir -Recurse -Force }
vpk pack `
    --packId $AppName `
    --packVersion $PackVersion `
    --packDir $PublishDir `
    --mainExe "$AppName.exe" `
    --icon (Join-Path $RootDir "Argonaut/Assets/Icon/argonaut.ico") `
    --delta None `
    --msi `
    --instLocation PerUser `
    --outputDir $VelopackOutDir `
    -r $Rid

Write-Host "Done: $VelopackOutDir (.msi, .nupkg, release feed)"
