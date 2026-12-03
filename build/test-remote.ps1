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
  Use -Target local to run the same steps on this machine, in place.
  Coyote needs a .NET 8 runtime; if the host has none it is recorded as "not run (no .NET 8 runtime)".
.EXAMPLE
  pwsh build/test-remote.ps1 -Host user@linux-x64-host -StressSeconds 300
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Alias('Host')][string]$Target,
    [int]$StressSeconds = 300
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logDir = Join-Path $root "artifacts/platform-runs/$($Target -replace '[^A-Za-z0-9_.-]', '_')"
New-Item -ItemType Directory -Force $logDir | Out-Null
$sshOpts = @('-o', 'BatchMode=yes', '-o', 'ServerAliveInterval=30')

$steps = @(
    @{ Name = 'tests';  Cmd = 'dotnet test --project tests/LockFob.Tests -c Release' },
    @{ Name = 'hooks';  Cmd = 'dotnet test --project tests/LockFob.Tests.Hooks -c Release' },
    @{ Name = 'coyote'; Cmd = 'dotnet test --project tests/LockFob.Coyote -c Release' },
    @{ Name = 'stress'; Cmd = "dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds $StressSeconds" }
)

if ($Target -eq 'local') {
    Push-Location $root
    try {
        "== local: $([System.Runtime.InteropServices.RuntimeInformation]::OSDescription) $([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)" | Tee-Object (Join-Path $logDir 'env.txt')
        dotnet --info | Out-File (Join-Path $logDir 'dotnet-info.txt')
        foreach ($s in $steps) {
            if ($s.Name -eq 'coyote' -and -not ((dotnet --list-runtimes) -match 'Microsoft\.NETCore\.App 8\.')) {
                "RESULT coyote not run (no .NET 8 runtime)" | Tee-Object (Join-Path $logDir 'coyote.log'); continue
            }
            Invoke-Expression "$($s.Cmd) *>&1" | Tee-Object (Join-Path $logDir "$($s.Name).log") | Select-Object -Last 15
            "RESULT $($s.Name) exit=$LASTEXITCODE" | Tee-Object -Append (Join-Path $logDir "$($s.Name).log")
        }
    } finally { Pop-Location }
    return
}

$keys = @('build/LockFob.snk', 'build/LockFob.publickey.props')
foreach ($k in $keys) { if (-not (Test-Path (Join-Path $root $k))) { throw "Missing $k - run build/new-key.ps1 first." } }

$tmp = Join-Path ([IO.Path]::GetTempPath()) "lockfob-$stamp-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
New-Item -ItemType Directory $tmp | Out-Null
$tar = Join-Path $tmp 'src.tar'
$keyTar = Join-Path $tmp 'keys.tar'
try {
    git -C $root archive --format=tar -o $tar HEAD
    if ($LASTEXITCODE) { throw 'git archive failed' }
    # Relative output names: GNU tar and scp read "D:\..." as host:path.
    Push-Location $tmp
    tar -C $root -cf keys.tar @keys
    if ($LASTEXITCODE) { throw 'tar of key files failed' }
    $rdir = "lockfob-ci/$stamp"
    ssh @sshOpts $Target "mkdir -p ~/$rdir"
    if ($LASTEXITCODE) { throw "ssh to $Target failed" }
    scp @sshOpts -q src.tar keys.tar "${Target}:$rdir/"
    if ($LASTEXITCODE) { throw 'scp failed' }
    Pop-Location

    $remote = @'
set -u
cd "$HOME/__RDIR__"
tar -xf src.tar && tar -xf keys.tar && rm -f src.tar keys.tar
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 COYOTE_CLI_TELEMETRY_OPTOUT=1
echo "== env: $(uname -srm)"; (grep PRETTY_NAME /etc/os-release 2>/dev/null || sw_vers 2>/dev/null) || true
dotnet --info > dotnet-info.txt 2>&1
dotnet --version; dotnet --list-runtimes
run() { name=$1; shift; echo "== step $name: $*"; "$@" > "$name.log" 2>&1; rc=$?; tail -n 15 "$name.log"; echo "RESULT $name exit=$rc"; }
run tests  dotnet test --project tests/LockFob.Tests -c Release
run hooks  dotnet test --project tests/LockFob.Tests.Hooks -c Release
if dotnet --list-runtimes | grep -q 'Microsoft.NETCore.App 8\.'; then
  run coyote dotnet test --project tests/LockFob.Coyote -c Release
else
  echo "RESULT coyote not run (no .NET 8 runtime)"
fi
run stress dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds __SECS__
'@
    $remote = $remote.Replace('__RDIR__', $rdir).Replace('__SECS__', "$StressSeconds") -replace "`r", ''
    $remote | ssh @sshOpts $Target 'bash -s' 2>&1 | Tee-Object (Join-Path $logDir 'summary.txt')

    # Pull full logs back (best effort), then always remove the remote work directory including key files.
    Push-Location $logDir
    foreach ($f in 'tests', 'hooks', 'coyote', 'stress') { scp @sshOpts -q "${Target}:$rdir/$f.log" "$f.log" 2>$null }
    scp @sshOpts -q "${Target}:$rdir/dotnet-info.txt" 'dotnet-info.txt' 2>$null
    Pop-Location
} finally {
    Set-Location $root
    if ($rdir) { ssh @sshOpts $Target "rm -rf ~/$rdir" }
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
