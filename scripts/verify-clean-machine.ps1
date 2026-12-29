[CmdletBinding()]
param(
    [switch]$SkipInstallerBuild
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
$origDataDir = $env:DEVCTL_DATA_DIR
$cleanDataDir = $null

try {
    $propsPath = Join-Path $repoRoot 'Directory.Build.props'
    [xml]$props = Get-Content -Path $propsPath -Raw
    $version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1).Trim()
    Write-Host "=== DevCtl Phase 5 Clean-Machine Verification Matrix v$version ===" -ForegroundColor Cyan

    # Step 1: Security guardrails
    Write-Host "`n[1/4] Running static security guardrail checks..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'security-check.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "Security guardrail check failed with exit code $LASTEXITCODE"
    }

    # Step 2: Build Release (warnings as errors; allow transient NuGet advisory feed timeout NU1900) + run all tests
    Write-Host "`n[2/4] Building Release (TreatWarningsAsErrors) & running unit tests..." -ForegroundColor Yellow
    dotnet build DevCtl.sln -c Release -p:TreatWarningsAsErrors=true -p:WarningsNotAsErrors=NU1900
    if ($LASTEXITCODE -ne 0) {
        throw "Release build failed with exit code $LASTEXITCODE"
    }
    dotnet test DevCtl.Tests\DevCtl.Tests.csproj -c Release --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "Unit tests failed with exit code $LASTEXITCODE"
    }

    # Step 3: Isolated clean-slate DEVCTL_DATA_DIR CLI smoke test
    Write-Host "`n[3/4] Running isolated clean-slate DEVCTL_DATA_DIR CLI smoke test..." -ForegroundColor Yellow
    $cleanDataDir = Join-Path $env:TEMP ("devctl_clean_smoke_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $cleanDataDir -Force | Out-Null

    $cliExe = Join-Path $repoRoot 'DevCtl.Cli\bin\Release\net10.0\devctl.exe'
    if (-not (Test-Path $cliExe)) {
        throw "CLI executable not found at $cliExe"
    }

    $env:DEVCTL_DATA_DIR = $cleanDataDir
    try {
        & $cliExe version
        if ($LASTEXITCODE -ne 0) { throw "devctl version failed" }

        & $cliExe doctor | Out-Host
        & $cliExe list | Out-Host

        $cleanDb = Join-Path $cleanDataDir 'devctl.db'
        if (-not (Test-Path $cleanDb)) {
            throw "Expected clean-slate SQLite DB at $cleanDb, but it was not created."
        }
        Write-Host "  Verified isolated DB created at: $cleanDb" -ForegroundColor Green
    }
    finally {
        if ($null -eq $origDataDir) {
            Remove-Item Env:DEVCTL_DATA_DIR -ErrorAction SilentlyContinue
        }
        else {
            $env:DEVCTL_DATA_DIR = $origDataDir
        }
    }

    # Step 4: Installer & SHA-256 verification
    if (-not $SkipInstallerBuild) {
        Write-Host "`n[4/4] Verifying Windows installer bundle & SHA-256 checksums..." -ForegroundColor Yellow
        $distDir = Join-Path $repoRoot 'dist'
        $installerPath = Join-Path $distDir "DevCtl-Setup-v$version-win-x64.exe"
        $checksumPath = Join-Path $distDir 'SHA256SUMS.txt'

        if (-not (Test-Path $installerPath) -or -not (Test-Path $checksumPath)) {
            Write-Host "  Installer or checksum missing — running build-installer.ps1 -SkipTests..." -ForegroundColor DarkGray
            & (Join-Path $repoRoot 'build-installer.ps1') -SkipTests
            if ($LASTEXITCODE -ne 0) {
                throw "build-installer.ps1 failed with exit code $LASTEXITCODE"
            }
        }

        $actualHash = (Get-FileHash -Path $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $checksumLine = (Get-Content -Path $checksumPath -Raw).Trim()
        $expectedHash = ($checksumLine -split '\s+')[0].ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 mismatch! Expected: $expectedHash, Actual: $actualHash"
        }
        Write-Host "  SHA-256 verified: $actualHash" -ForegroundColor Green

        $devctlCmd = Join-Path $repoRoot 'publish\win-x64\bin\devctl.cmd'
        if (Test-Path $devctlCmd) {
            & $devctlCmd version
            if ($LASTEXITCODE -ne 0) { throw "publish\win-x64\bin\devctl.cmd version failed" }
        }
        $gswCmd = Join-Path $repoRoot 'publish\win-x64\bin\gsw.cmd'
        if (Test-Path $gswCmd) {
            & $gswCmd version
            if ($LASTEXITCODE -ne 0) { throw "publish\win-x64\bin\gsw.cmd version failed" }
        }
    }
    else {
        Write-Host "`n[4/4] Skipping installer verification (-SkipInstallerBuild)." -ForegroundColor DarkGray
    }

    Write-Host "`n[PASS] Phase 5 Clean-Machine Verification Matrix" -ForegroundColor Green
}
finally {
    if ($cleanDataDir -and (Test-Path $cleanDataDir)) {
        Remove-Item -Path $cleanDataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
