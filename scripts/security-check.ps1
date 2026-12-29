# Static security guardrail check (runs in both local prek & GitHub Actions CI)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$failures = New-Object System.Collections.Generic.List[string]

$codeFiles = Get-ChildItem -Path $root -Recurse -File -Include *.cs | Where-Object {
    $_.FullName -notmatch '[\\/](bin|obj|DevCtl\.Tests)[\\/]'
}

foreach ($file in $codeFiles) {
    $rawLines = Get-Content $file.FullName
    # Strip single-line comments so docstrings describing banned patterns don't false-positive
    $codeOnly = ($rawLines | ForEach-Object { $_ -replace '//.*$', '' }) -join "`n"
    $rel = $file.FullName.Substring($root.Length).TrimStart('\', '/')

    # 1. Ban cmd.exe shell invocation (word-bounded so cmd.ExecuteReader() doesn't match)
    if ($codeOnly -match '(?i)\bcmd\.exe\b') {
        $failures.Add("[SEC-1] Banned 'cmd.exe' invocation found in $rel")
    }

    # 2. Ban flat ProcessStartInfo.Arguments assignment (require ArgumentList)
    if ($codeOnly -match '\bArguments\s*=') {
        $failures.Add("[SEC-1] Unsafe flat 'Arguments =' found in $rel (use ProcessStartInfo.ArgumentList)")
    }

    # 3. Ban PowerShell -Command string interpolation
    if ($codeOnly -match '(?i)"-Command"') {
        $failures.Add("[SEC-1] Banned PowerShell '-Command' interpolation found in $rel (use -File + ArgumentList)")
    }

    # 4. Restrict UseShellExecute = true strictly to AppLauncher.cs (PathGuard-validated protocol URIs only)
    if ($codeOnly -match 'UseShellExecute\s*=\s*true' -and $rel -notmatch 'AppLauncher\.cs$') {
        $failures.Add("[SEC-4] UseShellExecute = true found outside AppLauncher.cs in $rel")
    }

    # 5. Ban hardcoded secret token literals in production code
    if ($codeOnly -match '(?:ghp|gho|ghu|ghs)_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z\-_]{30,}|AKIA[0-9A-Z]{16}') {
        $failures.Add("[SEC-2] Potential hardcoded secret token found in $rel")
    }
}

# 4. Enforce least-privilege app.manifest (asInvoker, never requireAdministrator)
$manifest = Join-Path (Join-Path $root 'DevCtl.UI') 'app.manifest'
if (-not (Test-Path $manifest)) {
    $failures.Add("[SEC-PRIV] Missing DevCtl.UI\app.manifest")
} else {
    $mText = Get-Content -Raw $manifest
    if ($mText -notmatch 'level="asInvoker"' -or $mText -match 'requireAdministrator') {
        $failures.Add("[SEC-PRIV] app.manifest must specify level=`"asInvoker`" (never requireAdministrator)")
    }
}

if ($failures.Count -gt 0) {
    Write-Host "SECURITY GUARDRAIL CHECK FAILED:" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

Write-Host "[PASS] DevCtl security guardrails verified across $($codeFiles.Count) C# source files." -ForegroundColor Green
exit 0
