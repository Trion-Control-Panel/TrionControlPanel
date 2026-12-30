<#
.SYNOPSIS
    Build and package Trion Control Panel + its self-update helper for one or both platforms.

.DESCRIPTION
    Produces self-contained publishes of Trion.Web and Trion.Web.Updater, bundles
    the updater into an updater/ subfolder of Trion.Web's own output, and archives
    the result (.zip for Windows, .tar.gz for Linux) for upload via the
    /admin/trion-web-releases page on Phoenix -- served back out to running
    instances via GET /Trion/web/update for self-update.

.PARAMETER Os
    windows | linux | both (default: both)

.PARAMETER Output
    Output directory (default: dist/)

    Linux also gets TrionSetup-X-linux.tar.gz (+ .sig): the install package (Trion.Web's archive, Trion Agent,
    install.sh and its units) that Phoenix hands out as "Install on Linux" (os "linux-setup").
#>
[CmdletBinding()]
param(
    [ValidateSet('windows', 'linux', 'both')]
    [string]$Os = 'both',
    [string]$Output = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$version  = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw).Trim()
$distDir  = if ($Output) { $Output } else { Join-Path $repoRoot 'dist' }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

function Publish-Platform {
    param(
        [string]$Rid,
        [string]$OsLabel,
        [string]$ArchiveExt
    )

    Write-Host "==> Publishing Trion.Web for $Rid ($OsLabel)..." -ForegroundColor Cyan

    $webProj     = Join-Path $repoRoot 'src\Trion.Web\Trion.Web.csproj'
    $updaterProj = Join-Path $repoRoot 'src\Trion.Web.Updater\Trion.Web.Updater.csproj'
    $webOut      = Join-Path $repoRoot "src\Trion.Web\bin\Release\net10.0\$Rid\publish"
    $updaterOut  = Join-Path $repoRoot "src\Trion.Web.Updater\bin\Release\net10.0\$Rid\publish"

    dotnet publish $webProj -c Release -r $Rid --self-contained true | Out-Null
    dotnet publish $updaterProj -c Release -r $Rid --self-contained true | Out-Null

    $stageDir = Join-Path $distDir "TrionWeb-$version-$OsLabel"
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    Copy-Item $webOut $stageDir -Recurse

    $updaterStage = Join-Path $stageDir 'updater'
    New-Item -ItemType Directory -Force -Path $updaterStage | Out-Null
    Copy-Item (Join-Path $updaterOut '*') $updaterStage -Recurse -Force

    # Windows: Trion Agent in agent\, which Trion.Web starts itself (WindowsAgentHost); game servers
    # are started through it. Not AOT, so packaging needs no C++ tools. Linux installs its agent as a
    # service of its own (deploy/linux/install.sh --agent).
    if ($OsLabel -eq 'windows') {
        $agentProj = Join-Path $repoRoot 'src\Trion.Agent\Trion.Agent.csproj'
        dotnet publish $agentProj -c Release -r $Rid --self-contained true -p:PublishAot=false `
            -o (Join-Path $stageDir 'agent') | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Publishing Trion Agent failed." }
    }

    # Windows gets Trion.exe: Trion Control Panel in its own window (WebView2) instead of a browser.
    # Single file, so it can run from a copy and never lock the install folder for updates.
    if ($OsLabel -eq 'windows') {
        $windowProj = Join-Path $repoRoot 'src\Trion.Web.Window\Trion.Web.Window.csproj'
        $windowOut  = Join-Path $repoRoot "src\Trion.Web.Window\bin\Release\window-publish"
        dotnet publish $windowProj -c Release -r $Rid --self-contained true -o $windowOut `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Publishing the Trion window failed." }
        Copy-Item (Join-Path $windowOut 'Trion.exe') $stageDir -Force
    }

    $archivePath = Join-Path $distDir "TrionWeb-$version-$OsLabel.$ArchiveExt"
    if (Test-Path $archivePath) { Remove-Item $archivePath -Force }

    if ($ArchiveExt -eq 'zip') {
        # Windows' tar.exe (bsdtar) writes a normal zip several times faster than Compress-Archive
        tar -a -c -f $archivePath -C $stageDir .
        if ($LASTEXITCODE -ne 0) { throw "tar could not write $archivePath" }
    }
    else {
        # tar.exe ships with Windows 10 1803+ / Server 2019+
        tar -czf $archivePath -C $stageDir .
    }

    Write-Host "==> Wrote $archivePath" -ForegroundColor Green

    # Installed copies refuse unsigned updates (see ReleaseSignature.cs). The key is
    # read from $env:TRION_RELEASE_SIGNING_KEY or ~/.trion/release-signing-key.pem.
    Write-Host "==> Signing $archivePath..." -ForegroundColor Cyan
    dotnet run --project $signerProj -c Release -- sign --archive $archivePath --version $version --os $OsLabel
    if ($LASTEXITCODE -ne 0) { throw "Signing failed for $archivePath -- do not upload it." }
}

$signerProj = Join-Path $repoRoot 'tools\Trion.ReleaseSigner\Trion.ReleaseSigner.csproj'

if ($Os -in @('windows', 'both')) { Publish-Platform -Rid 'win-x64' -OsLabel 'windows' -ArchiveExt 'zip' }
# Linux: the install package (TrionSetup-X-linux.tar.gz, os "linux-setup"), what "Install on Linux" downloads.
# The self-update archive holds Trion.Web only; a first install also needs Trion Agent and install.sh with its
# units, so this package carries them all: unpack it and run "sudo bash install.sh" (it finds the rest next to it).
function New-LinuxSetup {
    $archive = Join-Path $distDir "TrionWeb-$version-linux.tar.gz"
    if (-not (Test-Path $archive)) { throw "No $archive to put into the install package." }
    $name  = "TrionSetup-$version-linux"
    $stage = Join-Path $distDir $name
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null

    Write-Host "==> Publishing Trion Agent for linux-x64..." -ForegroundColor Cyan
    # No Native AOT: it cannot be cross-compiled (install.sh runs it as a self-contained program)
    dotnet publish (Join-Path $repoRoot 'src\Trion.Agent\Trion.Agent.csproj') -c Release -r linux-x64 --self-contained true `
        -p:PublishAot=false -o (Join-Path $stage 'agent') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Publishing Trion Agent for Linux failed." }

    Copy-Item $archive $stage
    # The script and units with Linux line endings, whatever the checkout gave them
    foreach ($file in Get-ChildItem (Join-Path $repoRoot 'deploy\linux') -File) {
        $text = [IO.File]::ReadAllText($file.FullName) -replace "`r`n", "`n"
        [IO.File]::WriteAllText((Join-Path $stage $file.Name), $text, [Text.UTF8Encoding]::new($false))
    }

    $setup = Join-Path $distDir "$name.tar.gz"
    if (Test-Path $setup) { Remove-Item $setup -Force }
    tar -czf $setup -C $distDir $name
    if ($LASTEXITCODE -ne 0) { throw "Packing $setup failed." }
    Write-Host "==> Wrote $setup" -ForegroundColor Green

    dotnet run --project $signerProj -c Release -- sign --archive $setup --version $version --os linux-setup
    if ($LASTEXITCODE -ne 0) { throw "Signing failed for $setup -- do not upload it." }
}

if ($Os -in @('linux', 'both')) {
    Publish-Platform -Rid 'linux-x64' -OsLabel 'linux' -ArchiveExt 'tar.gz'
    New-LinuxSetup
}

Write-Host "`nPublish them, each with its .sig." -ForegroundColor Yellow
