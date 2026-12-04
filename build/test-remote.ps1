# Copyright (c) Allied Bits Ltd.
# Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
<#
.SYNOPSIS
  Runs the LockFob verification suite on an ssh host (or locally) and prints a summary.
.DESCRIPTION
  Ships `git archive HEAD` (so research/, bin/, obj/, .git/ and other untracked or ignored content are excluded) to
  ~/lockfob-ci/<timestamp> on the host, then runs: dotnet test -c Release for LockFob.Tests, LockFob.Tests.Hooks and
  LockFob.Coyote, then LockFob.Stress --scenario all. Full logs are copied back to artifacts/platform-runs/<host>/
  and the remote work directory is deleted at the end.
  PowerShell on the host is probed, not assumed on PATH: the first of `pwsh` on PATH, ~/.dotnet/tools/pwsh,
  /usr/local/bin/pwsh, /opt/homebrew/bin/pwsh, /opt/microsoft/powershell/7/pwsh, /usr/local/microsoft/powershell/7/pwsh,
  then the preview builds (`pwsh-preview` on PATH, /usr/local/bin/pwsh-preview, /usr/local/microsoft/powershell/7-preview/pwsh) that reports
  major version 7 or later is used, and logged.
  Strong-name key: the local development key (build/LockFob.snk) is NOT copied to the host. If PowerShell is found on
  the host, `pwsh build/new-key.ps1` generates a key there. Otherwise a throwaway key is generated locally by
  build/new-key.ps1 into a temporary directory and shipped (it is deleted locally and remotely at the end; it is
  not the local development key). -CopyLocalKey explicitly opts in to shipping the local development key instead.
  Exits 1 if any step fails or reports no result, or if the remote cleanup fails; otherwise 0.
  -Target local runs the same steps on this machine, in place (working tree, not git archive).
  -SelfTest runs a passing and a deliberately failing step locally; it must exit 1.
  Coyote needs a .NET 8 runtime; if the host has none it is recorded as "not run (no .NET 8 runtime)".
  -Hosts runs the host-application tests instead of the steps above: `pwsh build/test-hosts.ps1 -KeepResults` on the
  host (PowerShell 7 must be installed there), then fetches artifacts/hosts/manifest.json and artifacts/hosts-results/
  (test results, diagnostic logs, each host's report JSON) back to artifacts/remote/<label>/, together with the log.
  -Label names that folder (default: the host name with unsafe characters replaced).
.EXAMPLE
  pwsh build/test-remote.ps1 -Host user@host -StressSeconds 300
.EXAMPLE
  pwsh build/test-remote.ps1 -Host user@host -Hosts -Label linux-x64
#>
[CmdletBinding()]
param(
    [Alias('Host')][ValidatePattern('^[A-Za-z0-9_.@:\[\]][A-Za-z0-9_.@:\[\]-]*$')][string]$Target,
    [int]$StressSeconds = 300,
    [switch]$CopyLocalKey,
    [switch]$Hosts,
    [ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$Label,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
if (-not $SelfTest -and -not $Target) { throw "-Host is required (or use -SelfTest)." }
if ($Hosts -and ($SelfTest -or $Target -eq 'local')) { throw "-Hosts runs on an ssh host; locally run build/test-hosts.ps1." }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sshOpts = @('-o', 'BatchMode=yes', '-o', 'ServerAliveInterval=30')

$steps = @(
    @{ Name = 'tests';  Cmd = 'dotnet test --project tests/LockFob.Tests -c Release' },
    @{ Name = 'hooks';  Cmd = 'dotnet test --project tests/LockFob.Tests.Hooks -c Release' },
    @{ Name = 'coyote'; Cmd = 'dotnet test --project tests/LockFob.Coyote -c Release' },
    @{ Name = 'stress'; Cmd = "dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds $StressSeconds" }
)
if ($Hosts) {
    $steps = @(@{ Name = 'hosts'; Cmd = '"$PWSH" -NoProfile -File build/test-hosts.ps1 -KeepResults' })
}
if ($SelfTest) {
    $Target = 'local'
    $steps = @(
        @{ Name = 'selftest-pass'; Cmd = 'pwsh -NoProfile -Command "exit 0"' },
        @{ Name = 'selftest-fail'; Cmd = 'pwsh -NoProfile -Command "exit 3"' }
    )
}
# -SelfTest logs go to their own folder so they never overwrite the logs of a real local run.
$logName = if ($SelfTest) { 'selftest' } elseif ($Label) { $Label } else { $Target -replace '[^A-Za-z0-9_.-]', '_' }
$logDir = Join-Path $root "artifacts/$(if ($Hosts) { 'remote' } else { 'platform-runs' })/$logName"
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
if ($CopyLocalKey) {
    foreach ($k in $keys) { if (-not (Test-Path (Join-Path $root $k))) { throw "Missing $k - run build/new-key.ps1 first." } }
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) "lockfob-$stamp-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
New-Item -ItemType Directory $tmp | Out-Null
$rdir = $null
try {
    git -C $root archive --format=tar -o (Join-Path $tmp 'src.tar') HEAD
    if ($LASTEXITCODE) { throw 'git archive failed' }
    # Strong-name key source: remote pwsh (nothing shipped) > throwaway key generated locally > -CopyLocalKey.
    # Probe for PowerShell 7+: the non-interactive ssh PATH often lacks /usr/local/bin and similar directories.
    $probe = @'
for c in pwsh "$HOME/.dotnet/tools/pwsh" /usr/local/bin/pwsh /opt/homebrew/bin/pwsh /opt/microsoft/powershell/7/pwsh \
         /usr/local/microsoft/powershell/7/pwsh \
         pwsh-preview /usr/local/bin/pwsh-preview /usr/local/microsoft/powershell/7-preview/pwsh; do
  p=$(command -v "$c" 2>/dev/null) || continue
  m=$("$p" -NoProfile -NonInteractive -Command '$PSVersionTable.PSVersion.Major' </dev/null 2>/dev/null | tr -d '\r')
  case "$m" in ''|*[!0-9]*) continue ;; esac
  if [ "$m" -ge 7 ]; then echo "PWSH=$p"; exit 0; fi
done
exit 1
'@
    # Piping a string to ssh appends a Windows newline (CR LF): end the script with LF so that its last command
    # ("exit ...") is complete before that CR arrives, and drop any CR inside it.
    $probe = ($probe -replace "`r", '') + "`n"
    $remotePwsh = $null
    $probeOut = @($probe | ssh @sshOpts $Target 'bash -s')
    if ($LASTEXITCODE -eq 0) {
        # The whole line: the path may contain spaces.
        $pwshLine = $probeOut | Where-Object { $_ -match '^PWSH=(.+)$' } | Select-Object -First 1
        if ($pwshLine -and $pwshLine -match '^PWSH=(.+)$') { $remotePwsh = $Matches[1].TrimEnd("`r") }
    }
    Write-Host "== remote PowerShell: $(if ($remotePwsh) { $remotePwsh } else { 'not found' })"
    $keyMode = 'remote'
    if ($CopyLocalKey) { $keyMode = 'copy-local' }
    elseif (-not $remotePwsh) { $keyMode = 'throwaway' }
    if ($Hosts -and -not $remotePwsh) {
        throw "pwsh (PowerShell 7) not found on $Target; -Hosts runs build/test-hosts.ps1 there."
    }
    Write-Host "== strong-name key mode: $keyMode"
    # Relative names below: GNU tar and scp read "D:\..." as host:path.
    Push-Location $tmp
    $uploads = @('src.tar')
    if ($keyMode -eq 'copy-local') {
        tar -C $root -cf keys.tar @keys
        if ($LASTEXITCODE) { throw 'tar of key files failed' }
        $uploads += 'keys.tar'
    } elseif ($keyMode -eq 'throwaway') {
        & (Join-Path $PSScriptRoot 'new-key.ps1') -OutDir (Join-Path $tmp 'keystage/build') | Out-Null
        tar -C keystage -cf keys.tar @keys
        if ($LASTEXITCODE) { throw 'tar of throwaway key files failed' }
        $uploads += 'keys.tar'
    }
    $newRdir = "lockfob-ci/$stamp-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
    ssh @sshOpts $Target "umask 077; mkdir -p ~/$newRdir"
    if ($LASTEXITCODE) { throw "ssh to $Target failed" }
    $rdir = $newRdir   # set only once the remote directory exists, so cleanup runs only for a directory we created
    scp @sshOpts -q @uploads "${Target}:$rdir/"
    if ($LASTEXITCODE) { throw 'scp failed' }
    Pop-Location

    $remote = @'
set -u
umask 077
cd "$HOME/__RDIR__"
chmod 700 .
PWSH='__PWSH__'
tar -xf src.tar && rm -f src.tar
if [ -f keys.tar ]; then tar -xf keys.tar && rm -f keys.tar; else "$PWSH" -NoProfile -File build/new-key.ps1 </dev/null || exit 1; fi
chmod 600 build/LockFob.snk
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 COYOTE_CLI_TELEMETRY_OPTOUT=1
echo "== env: $(uname -srm)"; (grep PRETTY_NAME /etc/os-release 2>/dev/null || sw_vers 2>/dev/null) || true
dotnet --info > dotnet-info.txt 2>&1 </dev/null
echo "== dotnet --version"; dotnet --version </dev/null
echo "== dotnet --list-sdks"; dotnet --list-sdks </dev/null
echo "== dotnet --list-runtimes"; dotnet --list-runtimes </dev/null
fail=0
# Every command reads /dev/null: under `bash -s` stdin is the rest of this script, which a child could swallow.
run() { name=$1; shift; echo "== step $name: $*"; "$@" > "$name.log" 2>&1 </dev/null; rc=$?; tail -n 15 "$name.log"; echo "RESULT $name exit=$rc"; [ $rc -eq 0 ] || fail=1; }
__STEPS__
exit $fail
'@
    $standardSteps = @'
run tests  dotnet test --project tests/LockFob.Tests -c Release
run hooks  dotnet test --project tests/LockFob.Tests.Hooks -c Release
if dotnet --list-runtimes | grep -q 'Microsoft.NETCore.App 8\.'; then
  run coyote dotnet test --project tests/LockFob.Coyote -c Release
else
  echo "RESULT coyote not run (no .NET 8 runtime)"
fi
run stress dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds __SECS__
'@
    # Host-application tests; the manifest and results are packed for the fetch below whatever the outcome.
    $hostSteps = @'
run hosts "$PWSH" -NoProfile -File build/test-hosts.ps1 -KeepResults
tar -cf hosts-results.tar artifacts/hosts/manifest.json artifacts/hosts-results 2>/dev/null || true
'@
    $remote = $remote.Replace('__STEPS__', $(if ($Hosts) { $hostSteps } else { $standardSteps }))
    # The probed path goes inside single quotes in the script: escape any single quote in it as '\''.
    $quotedPwsh = "$remotePwsh".Replace("'", "'\''")
    $remote = $remote.Replace('__PWSH__', $quotedPwsh).Replace('__RDIR__', $rdir).Replace('__SECS__', "$StressSeconds") -replace "`r", ''
    $remote += "`n"   # see $probe above
    $summaryFile = Join-Path $logDir 'summary.txt'
    $remote | ssh @sshOpts $Target 'bash -s' 2>&1 | Tee-Object $summaryFile
    $sshRc = $LASTEXITCODE
    if ($sshRc -ne 0) { $failed = $true; $results['ssh'] = "exit=$sshRc" }

    $text = Get-Content $summaryFile -Raw
    $stepNames = @($steps | ForEach-Object { $_.Name })
    foreach ($n in $stepNames) {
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
    foreach ($f in $stepNames) { scp @sshOpts -q "${Target}:$rdir/$f.log" "$f.log" 2>$null }
    scp @sshOpts -q "${Target}:$rdir/dotnet-info.txt" 'dotnet-info.txt' 2>$null
    if ($Hosts) {
        # Replace any results of an earlier run, so the folder holds exactly this run's manifest and reports.
        Remove-Item -Recurse -Force 'artifacts' -ErrorAction SilentlyContinue
        scp @sshOpts -q "${Target}:$rdir/hosts-results.tar" 'hosts-results.tar' 2>$null
        if ($LASTEXITCODE -eq 0) {
            tar -xf hosts-results.tar
            Remove-Item -Force hosts-results.tar
        }
        if (-not (Test-Path 'artifacts/hosts/manifest.json')) {
            Write-Warning "No host manifest was fetched from $Target."
            $results['manifest'] = 'not fetched'
            $failed = $true
        }
    }
    Pop-Location
} catch {
    Write-Host "ERROR: $($_.Exception.Message)"
    $failed = $true
    $results['script'] = 'error'
} finally {
    Set-Location $root
    if ($rdir) {
        # Always remove the remote work directory, key file included; one retry.
        for ($i = 0; $i -lt 2; $i++) {
            ssh @sshOpts $Target "rm -rf ~/$rdir"
            if ($LASTEXITCODE -eq 0) { $cleanupFailed = $false; break }
            $cleanupFailed = $true
        }
        if ($cleanupFailed) { Write-Warning "Remote cleanup failed: ${Target}:~/$rdir still exists and contains a strong-name key file; delete it manually." }
    }
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
if ($cleanupFailed) { $failed = $true; $results['cleanup'] = 'FAILED' } else { $results['cleanup'] = 'ok' }
Write-Summary
exit ([int]$failed)
