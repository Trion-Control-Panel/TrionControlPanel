<#
.SYNOPSIS
    Build a Trion Control Panel release: the Windows installer, the signed self-update
    archives, and the retired Trion Desktop's last update.

.DESCRIPTION
    Produces in dist\:
      TrionSetup-X.X.X.X.exe                <- Windows installer: the TrionWeb service + Trion.exe (the window)
      TrionWeb-X.X.X.X-windows.zip (+ .sig) <- self-update archive, upload at /admin/trion-web-releases
      TrionWeb-X.X.X.X-linux.tar.gz (+ .sig)<- the same for Linux
      TrionSetup-X.X.X.X-linux.tar.gz (+ .sig) <- the Linux install package (Trion, Trion Agent, install.sh)
      TrionSetup-X.X.X.X.zip                <- the installer in a zip: the old Trion Desktop's last update
      version.txt                           <- current version string

    Trion Desktop (the WPF app) is retired; Trion.exe, the window of Trion Control Panel,
    replaces it on Windows. Desktop installs still ask Phoenix GET /Trion/desktop/update for
    the active release of Admin -> Trion Desktop (/admin/trion-desktop): their updater
    downloads that zip, runs the installer inside with /update=1 and starts Trion.Desktop.exe
    again, which the installer has made a copy of Trion.exe. So uploading TrionSetup-X.zip
    there (active, stable) moves every old install to Trion Control Panel. Installed copies of
    Trion Control Panel update themselves from the signed TrionWeb archives instead.

    Version format: RELEASE.FEATURES.BUGFIXES.BUILD
      RELEASE   0 = alpha/beta  |  1+ = stable
      FEATURES  increments when new features land
      BUGFIXES  increments for bugfix-only releases
      BUILD     auto-incremented every run

.PARAMETER Bump
    Component to increment: release | features | bugfixes
    Build number always auto-increments.

.PARAMETER Output
    Output directory (default: dist\)

.PARAMETER NoBump
    Do NOT increment any version digits (dry run).

.PARAMETER SkipBuild
    Reuse dist\TrionWeb-<version>-windows\ instead of publishing again.

.PARAMETER SkipInstaller
    Skip the Inno Setup installer (and so the old Desktop's update); archives only.

.PARAMETER Help
    Show this help and exit.

.EXAMPLE
    .\package-release.ps1
    .\package-release.ps1 -Bump features
    .\package-release.ps1 -NoBump
    .\package-release.ps1 -SkipInstaller
#>

[CmdletBinding()]
param(
    [ValidateSet('release', 'features', 'bugfixes', '')]
    [string]$Bump = '',
    [string]$Output = '',
    [switch]$NoBump,
    [switch]$SkipBuild,
    [switch]$SkipInstaller,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Help) {
    Get-Help $MyInvocation.MyCommand.Path -Detailed
    exit 0
}

# ── Paths ─────────────────────────────────────────────────────────────────────
$RepoRoot       = Split-Path -Parent $MyInvocation.MyCommand.Path
$VersionFile    = Join-Path $RepoRoot 'VERSION'
$BuildInstaller = Join-Path $RepoRoot 'scripts\build-installer.ps1'
$PackageWeb     = Join-Path $RepoRoot 'scripts\package-trion-web.ps1'

if (-not $Output) { $Output = Join-Path $RepoRoot 'dist' }

# ── Colour helpers ────────────────────────────────────────────────────────────
function Section([string]$msg) {
    Write-Host ''
    Write-Host '══════════════════════════════════════════' -ForegroundColor Cyan
    Write-Host "  $msg" -ForegroundColor Cyan
    Write-Host '══════════════════════════════════════════' -ForegroundColor Cyan
}
function Ok([string]$msg)   { Write-Host "  [+]  $msg" -ForegroundColor Green  }
function Info([string]$msg) { Write-Host "  [·]  $msg" -ForegroundColor Cyan   }
function Warn([string]$msg) { Write-Host "  [!]  $msg" -ForegroundColor Yellow }
function Die([string]$msg)  { Write-Host "`n  [x]  ERROR: $msg`n" -ForegroundColor Red; exit 1 }

# ── Pre-flight ────────────────────────────────────────────────────────────────
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Die ".NET SDK not found. Install from https://dotnet.microsoft.com/download"
}
if (-not (Test-Path $VersionFile)) { Die "VERSION file not found at $VersionFile" }

# ── 1. Version management ─────────────────────────────────────────────────────
Section '1/4  Version management'

$current = (Get-Content $VersionFile -Raw).Trim()
$parts   = $current -split '\.'

[int]$r = 0; [int]$f = 0; [int]$b = 0; [int]$n = 0
$valid = ($parts.Count -eq 4) `
      -and [int]::TryParse($parts[0], [ref]$r) `
      -and [int]::TryParse($parts[1], [ref]$f) `
      -and [int]::TryParse($parts[2], [ref]$b) `
      -and [int]::TryParse($parts[3], [ref]$n)
if (-not $valid) {
    Die "Invalid VERSION file: '$current'  -  expected RELEASE.FEATURES.BUGFIXES.BUILD"
}

if (-not $NoBump) {
    $n++
    switch ($Bump) {
        'release'  { $r++; $f = 0; $b = 0; $n = 1 }
        'features' { $f++;         $b = 0; $n = 1 }
        'bugfixes' {        $b++;          $n = 1 }
    }
    $version = "$r.$f.$b.$n"
    Set-Content -Path $VersionFile -Value $version -NoNewline
    Ok "Version bumped: $current -> $version  (every Trion project reads VERSION)"
} else {
    $version = $current
    Warn "Version NOT bumped (-NoBump): $version"
}

Write-Host ''
Write-Host "Version: $version" -ForegroundColor White
New-Item -ItemType Directory -Path $Output -Force | Out-Null

# ── 2. Windows: installer + signed self-update zip ────────────────────────────
Section '2/4  Windows  (installer + self-update zip)'

$setupExe = Join-Path $Output "TrionSetup-$version.exe"
if ($SkipInstaller) {
    if (-not $SkipBuild) { & $PackageWeb -Os windows -Output $Output }
    Warn 'Installer skipped (-SkipInstaller): no TrionSetup and no update for old Trion Desktop installs.'
} else {
    $biArgs = @{ NoBump = $true; Output = $Output }
    if ($SkipBuild) { $biArgs.SkipPublish = $true }
    & $BuildInstaller @biArgs
    if (-not (Test-Path $setupExe)) { Die "build-installer.ps1 did not produce $setupExe" }
    Ok "TrionSetup-$version.exe"
}

# ── 3. Linux: signed self-update archive ──────────────────────────────────────
Section '3/4  Linux  (self-update archive + install package)'

if ($SkipBuild) {
    Warn 'Skipped (-SkipBuild)'
} else {
    & $PackageWeb -Os linux -Output $Output
    Ok "TrionWeb-$version-linux.tar.gz"
    Ok "TrionSetup-$version-linux.tar.gz  (install package: Trion, Trion Agent, install.sh)"
}

# ── 4. The old Trion Desktop's last update ────────────────────────────────────
Section '4/4  The old Trion Desktop  (its last update)'

Set-Content -Path (Join-Path $Output 'version.txt') -Value $version -NoNewline
Ok "version.txt  ($version)"

if (Test-Path $setupExe) {
    # The Desktop updater extracts the zip it downloads and runs the .exe inside; Phoenix accepts only .zip there
    $legacyZip = Join-Path $Output "TrionSetup-$version.zip"
    if (Test-Path $legacyZip) { Remove-Item $legacyZip -Force }
    # The installer is LZMA-compressed already: zipping it again only costs time
    Compress-Archive -Path $setupExe -DestinationPath $legacyZip -CompressionLevel NoCompression
    Ok "TrionSetup-$version.zip  (upload at Admin -> Trion Desktop, active)"

    # The same zip is how installed Windows copies update: signed as the "windows-setup" release
    $signerProj = Join-Path $RepoRoot 'tools\Trion.ReleaseSigner\Trion.ReleaseSigner.csproj'
    dotnet run --project $signerProj -c Release -- sign --archive $legacyZip --version $version --os windows-setup
    if ($LASTEXITCODE -ne 0) { Die "Signing $legacyZip failed: do not upload it." }
    Ok "TrionSetup-$version.zip.sig  (upload both at /admin/trion-web-releases as Windows installer)"
} else {
    Warn 'No installer, so no update for old Trion Desktop installs.'
}

# ── Summary ───────────────────────────────────────────────────────────────────
Write-Host ''
Write-Host "Release ready!  Version $version" -ForegroundColor Green
Write-Host ''
Get-ChildItem $Output -File | Where-Object { $_.Name -like "*$version*" -or $_.Name -eq 'version.txt' } |
    ForEach-Object { Write-Host ("  {0,-44} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
Write-Host ''
Write-Host 'Next steps:' -ForegroundColor Cyan
Write-Host "  1. Publish the setup packages: TrionSetup-$version.zip"
Write-Host "     and TrionSetup-$version-linux.tar.gz, each with its .sig. They are the downloads and the updates;"
Write-Host '     the TrionWeb-* archives are only their parts and are never uploaded (no portable copies)'
Write-Host "  2. TrionSetup-$version.exe is the same installer, for a download outside Phoenix"
Write-Host "  3. Upload TrionSetup-$version.zip at Phoenix Admin -> Trion Desktop (/admin/trion-desktop), stable, and make it"
Write-Host '     active: old Trion Desktop installs update to Trion Control Panel from it'
Write-Host ''
