# Copyright (c) Allied Bits Ltd.
# Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
<#
.SYNOPSIS
  Runs the LockFob verification suite on an ssh host (or locally) and prints a summary.
.DESCRIPTION
  Ships `git archive HEAD` (so research/, bin/, obj/, .git/ and other untracked or ignored content are excluded) plus
  the git-ignored strong-name key files build/LockFob.snk and build/LockFob.publickey.props (local development keys,
  never printed) to ~/lockfob-ci/<timestamp> on the host, then runs: dotnet test -c Release for LockFob.Tests,
  LockFob.Tests.Hooks and LockFob.Coyote, then LockFob.Stress --scenario all. Full logs are copied back to
  artifacts/platform-runs/<host>/ and the remote work directory (keys included) is deleted at the end.
  Exits 1 if any step fails or reports no result, or if the remote cleanup fails; otherwise 0.
  -Target local runs the same steps on this machine, in place (working tree, not git archive).
  -SelfTest runs a passing and a deliberately failing step locally; it must exit 1.
  Coyote needs a .NET 8 runtime; if the host has none it is recorded as "not run (no .NET 8 runtime)".
.EXAMPLE
  pwsh build/test-remote.ps1 -Host user@linux-x64-host -StressSeconds 300
#>
[CmdletBinding()]
param(
    [Alias('Host')][ValidatePattern('^[A-Za-z0-9_.@:\[\]][A-Za-z0-9_.@:\[\]-]*$')][string]$Target,
    [int]$StressSeconds = 300,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
if (-not $SelfTest -and -not $Target) { throw "-Host is required (or use -SelfTest)." }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sshOpts = @('-o', 'BatchMode=yes', '-o', 'ServerAliveInterval=30')

$steps = @(
    @{ Name = 'tests';  Cmd = 'dotnet test --project tests/LockFob.Tests -c Release' },
    @{ Name = 'hooks';  Cmd = 'dotnet test --project tests/LockFob.Tests.Hooks -c Release' },
    @{ Name = 'coyote'; Cmd = 'dotnet test --project tests/LockFob.Coyote -c Release' },
    @{ Name = 'stress'; Cmd = "dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds $StressSeconds" }
)
if ($SelfTest) {
    $Target = 'local'
    $steps = @(
        @{ Name = 'selftest-pass'; Cmd = 'pwsh -NoProfile -Command "exit 0"' },
        @{ Name = 'selftest-fail'; Cmd = 'pwsh -NoProfile -Command "exit 3"' }
    )
}
$logDir = Join-Path $root "artifacts/platform-runs/$($Target -replace '[^A-Za-z0-9_.-]', '_')"
New-Item -ItemType Directory -Force $logDir | Out-Null

$results = [ordered]@{}   # step -> 'exit=N' | 'not run (...)' | 'no result ...'
$failed = $false
$cleanupFailed = $false

function Write-Summary {
    Write-Host "`n== Summary for $Target"
    foreach ($k in $results.Keys) { Write-Host ('{0,-14} {1}' -f $k, $results[$k]) }
    Write-Host ('OVERALL: ' + $(if ($failed) { 'FAIL' } else { 'PASS' }))
}

if ($Target -eq 'local') {
    Push-Location $root
    try {
        "== local: $([System.Runtime.InteropServices.RuntimeInformation]::OSDescription) $([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)" | Tee-Object (Join-Path $logDir 'env.txt')
        dotnet --info | Out-File (Join-Path $logDir 'dotnet-info.txt')
        foreach ($s in $steps) {
            $log = Join-Path $logDir "$($s.Name).log"
            if ($s.Name -eq 'coyote' -and -not ((dotnet --list-runtimes) -match 'Microsoft\.NETCore\.App 8\.')) {
                $results[$s.Name] = 'not run (no .NET 8 runtime)'
                'RESULT coyote not run (no .NET 8 runtime)' | Set-Content $log
                continue
            }
            Invoke-Expression "$($s.Cmd) *>&1" | Tee-Object $log | Select-Object -Last 15
            $rc = $LASTEXITCODE
            "RESULT $($s.Name) exit=$rc" | Tee-Object -Append $log
            $results[$s.Name] = "exit=$rc"
            if ($rc -ne 0) { $failed = $true }
        }
    } finally { Pop-Location }
    Write-Summary
    exit ([int]$failed)
}

$keys = @('build/LockFob.snk', 'build/LockFob.publickey.props')
foreach ($k in $keys) { if (-not (Test-Path (Join-Path $root $k))) { throw "Missing $k - run build/new-key.ps1 first." } }

$tmp = Join-Path ([IO.Path]::GetTempPath()) "lockfob-$stamp-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
New-Item -ItemType Directory $tmp | Out-Null
$rdir = $null
try {
    git -C $root archive --format=tar -o (Join-Path $tmp 'src.tar') HEAD
    if ($LASTEXITCODE) { throw 'git archive failed' }
    # Relative names below: GNU tar and scp read "D:\..." as host:path.
    Push-Location $tmp
    tar -C $root -cf keys.tar @keys
    if ($LASTEXITCODE) { throw 'tar of key files failed' }
    $rdir = "lockfob-ci/$stamp-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
    ssh @sshOpts $Target "umask 077; mkdir -p ~/$rdir"
    if ($LASTEXITCODE) { throw "ssh to $Target failed" }
    scp @sshOpts -q src.tar keys.tar "${Target}:$rdir/"
    if ($LASTEXITCODE) { throw 'scp failed' }
    Pop-Location

    $remote = @'
set -u
umask 077
cd "$HOME/__RDIR__"
chmod 700 .
tar -xf src.tar && tar -xf keys.tar && rm -f src.tar keys.tar
chmod 600 build/LockFob.snk
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 COYOTE_CLI_TELEMETRY_OPTOUT=1
echo "== env: $(uname -srm)"; (grep PRETTY_NAME /etc/os-release 2>/dev/null || sw_vers 2>/dev/null) || true
dotnet --info > dotnet-info.txt 2>&1
echo "== dotnet --version"; dotnet --version
echo "== dotnet --list-sdks"; dotnet --list-sdks
echo "== dotnet --list-runtimes"; dotnet --list-runtimes
fail=0
run() { name=$1; shift; echo "== step $name: $*"; "$@" > "$name.log" 2>&1; rc=$?; tail -n 15 "$name.log"; echo "RESULT $name exit=$rc"; [ $rc -eq 0 ] || fail=1; }
run tests  dotnet test --project tests/LockFob.Tests -c Release
run hooks  dotnet test --project tests/LockFob.Tests.Hooks -c Release
if dotnet --list-runtimes | grep -q 'Microsoft.NETCore.App 8\.'; then
  run coyote dotnet test --project tests/LockFob.Coyote -c Release
else
  echo "RESULT coyote not run (no .NET 8 runtime)"
fi
run stress dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds __SECS__
exit $fail
'@
    $remote = $remote.Replace('__RDIR__', $rdir).Replace('__SECS__', "$StressSeconds") -replace "`r", ''
    $summaryFile = Join-Path $logDir 'summary.txt'
    $remote | ssh @sshOpts $Target 'bash -s' 2>&1 | Tee-Object $summaryFile
    $sshRc = $LASTEXITCODE
    if ($sshRc -ne 0) { $failed = $true; $results['ssh'] = "exit=$sshRc" }

    $text = Get-Content $summaryFile -Raw
    foreach ($n in 'tests', 'hooks', 'coyote', 'stress') {
        if ($text -match "(?m)^RESULT $n exit=(\d+)") {
            $results[$n] = "exit=$($Matches[1])"
            if ([int]$Matches[1] -ne 0) { $failed = $true }
        } elseif ($text -match "(?m)^RESULT $n not run \((.*)\)") {
            $results[$n] = "not run ($($Matches[1]))"
        } else {
            $results[$n] = 'no result (connection dropped?)'
            $failed = $true
        }
    }

    # Pull full logs back (best effort); the exit status comes from the RESULT lines above.
    Push-Location $logDir
    foreach ($f in 'tests', 'hooks', 'coyote', 'stress') { scp @sshOpts -q "${Target}:$rdir/$f.log" "$f.log" 2>$null }
    scp @sshOpts -q "${Target}:$rdir/dotnet-info.txt" 'dotnet-info.txt' 2>$null
    Pop-Location
} catch {
    Write-Host "ERROR: $($_.Exception.Message)"
    $failed = $true
    $results['script'] = 'error'
} finally {
    Set-Location $root
    if ($rdir) {
        # Always remove the remote work directory, key files included; one retry.
        for ($i = 0; $i -lt 2; $i++) {
            ssh @sshOpts $Target "rm -rf ~/$rdir"
            if ($LASTEXITCODE -eq 0) { $cleanupFailed = $false; break }
            $cleanupFailed = $true
        }
        if ($cleanupFailed) { Write-Warning "Remote cleanup failed: ${Target}:~/$rdir still exists and contains local development key files; delete it manually." }
    }
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
if ($cleanupFailed) { $failed = $true; $results['cleanup'] = 'FAILED' } else { $results['cleanup'] = 'ok' }
Write-Summary
exit ([int]$failed)
