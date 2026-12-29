[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $repoRoot
try {
    $propsPath = Join-Path $repoRoot 'Directory.Build.props'
    if (-not (Test-Path $propsPath)) {
        throw "Directory.Build.props not found at $propsPath"
    }

    [xml]$props = Get-Content -Path $propsPath -Raw
    $version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($version)) {
        throw "Could not read <Version> from Directory.Build.props"
    }
    $version = $version.Trim()
    Write-Host "=== DevCtl Packaging Pipeline v$version ===" -ForegroundColor Cyan

    if (-not $SkipTests) {
        Write-Host "`n[1/4] Running Release unit tests..." -ForegroundColor Yellow
        dotnet test DevCtl.sln -c Release
        if ($LASTEXITCODE -ne 0) {
            throw "Unit tests failed with exit code $LASTEXITCODE"
        }
    }
    else {
        Write-Host "`n[1/4] Skipping unit tests (-SkipTests)." -ForegroundColor DarkGray
    }

    $publishDir = Join-Path $repoRoot 'publish\win-x64'
    $distDir = Join-Path $repoRoot 'dist'
    $binDir = Join-Path $publishDir 'bin'

    Write-Host "`n[2/4] Cleaning staging directories..." -ForegroundColor Yellow
    if (Test-Path $publishDir) { Remove-Item -Path $publishDir -Recurse -Force }
    if (Test-Path $distDir) { Remove-Item -Path $distDir -Recurse -Force }
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null

    Write-Host "`n[3/4] Publishing win-x64 binaries sequentially..." -ForegroundColor Yellow
    dotnet publish DevCtl.UI\DevCtl.UI.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $publishDir
    if ($LASTEXITCODE -ne 0) {
        throw "DevCtl.UI publish failed with exit code $LASTEXITCODE"
    }

    dotnet publish DevCtl.Cli\DevCtl.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $publishDir
    if ($LASTEXITCODE -ne 0) {
        throw "DevCtl.Cli publish failed with exit code $LASTEXITCODE"
    }

    New-Item -ItemType Directory -Path $binDir -Force | Out-Null
    $devctlShim = @"
@echo off
"%~dp0..\devctl.exe" %*
"@
    Set-Content -Path (Join-Path $binDir 'devctl.cmd') -Value $devctlShim -Encoding Ascii

    $gswSource = Join-Path (Split-Path -Parent $repoRoot) 'gsw\gsw.ps1'
    if (Test-Path $gswSource) {
        Copy-Item -Path $gswSource -Destination (Join-Path $binDir 'gsw.ps1') -Force
        $gswShim = @"
@echo off
where pwsh >nul 2>nul
if %ERRORLEVEL%==0 (
  pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0gsw.ps1" %*
) else (
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0gsw.ps1" %*
)
"@
        Set-Content -Path (Join-Path $binDir 'gsw.cmd') -Value $gswShim -Encoding Ascii
        Write-Host "  Bundled gsw.ps1 + gsw.cmd shim into publish\win-x64\bin\" -ForegroundColor Green
    }
    else {
        Write-Host "  Sibling gsw.ps1 not found at $gswSource; skipping gsw shim." -ForegroundColor DarkGray
    }

    if ($SkipInstaller) {
        Write-Host "`n[4/4] Skipping Inno Setup installer build (-SkipInstaller)." -ForegroundColor DarkGray
        return
    }

    Write-Host "`n[4/4] Building Inno Setup 6 installer..." -ForegroundColor Yellow
    $isccCandidates = @()
    $cmdIscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmdIscc) { $isccCandidates += $cmdIscc.Source }
    $isccCandidates += @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )

    $iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $iscc) {
        throw "Inno Setup 6 compiler (ISCC.exe) not found. Install Inno Setup 6 or run with -SkipInstaller."
    }

    & $iscc "/DMyAppVersion=$version" "installer\DevCtl.iss"
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }

    $installerPath = Join-Path $distDir "DevCtl-Setup-v$version-win-x64.exe"
    if (-not (Test-Path $installerPath)) {
        throw "Expected installer output not found: $installerPath"
    }

    $hash = (Get-FileHash -Path $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $fileInfo = Get-Item $installerPath
    $sizeMb = [Math]::Round($fileInfo.Length / 1MB, 2)
    $checksumLine = "$hash  $($fileInfo.Name)"
    Set-Content -Path (Join-Path $distDir 'SHA256SUMS.txt') -Value $checksumLine -Encoding Ascii

    Write-Host "`n=== Build Complete ===" -ForegroundColor Green
    Write-Host "  Installer : $installerPath"
    Write-Host "  Size      : $sizeMb MB"
    Write-Host "  SHA-256   : $hash"
    Write-Host "  Checksums : $(Join-Path $distDir 'SHA256SUMS.txt')"
}
finally {
    Pop-Location
}
