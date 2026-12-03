#Requires -Version 7
# Copyright (c) Allied Bits Ltd.
# Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
<#
.SYNOPSIS
  Builds the LockFob host applications, writes artifacts/hosts/manifest.json and runs the host orchestrator tests.
.DESCRIPTION
  For the selected environment, builds or publishes every expected host variant to artifacts/hosts/<Host>/<Variant>/
  (Console variants share one build), records each as built, failed (with reason) or skipped (allow-listed, with
  reason) in the manifest, then runs `dotnet test --project tests/LockFob.Tests.Hosts -c <Configuration>`.
  The manifest is written even when some builds failed; those rows then fail in the tests.
  Exits non-zero if any build failed or the tests failed.
  -Environment defaults from the OS (local-windows|local-linux|local-macos); ci-* when $env:CI is 'true'.
  -Only builds just the named hosts; manifest rows of other hosts are kept from the previous manifest.
.EXAMPLE
  pwsh build/test-hosts.ps1
  pwsh build/test-hosts.ps1 -Only Console -NoTest
#>
[CmdletBinding()]
param(
    [ValidateSet('local-windows', 'local-linux', 'local-macos', 'ci-windows', 'ci-linux', 'ci-macos')]
    [string]$Environment,
    [string]$Configuration = 'Release',
    [switch]$NoTest,
    [string[]]$Only
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------------------------------------------
# Expected host variants per environment ('Host/Variant'). Every expected variant must be built, or allow-listed below.
$portable = @('Console/default', 'Console/servergc', 'Console/restricted-pool', 'Aot/default', 'Worker/default', 'AspNetCore/default')
$ExpectedHosts = @{
    'local-windows' = $portable
    'local-linux'   = $portable
    'local-macos'   = $portable
    'ci-windows'    = $portable
    'ci-linux'      = $portable
    'ci-macos'      = $portable
}

# Allow-listed skips per environment: 'Host/Variant' = 'reason'. A skipped row is written to the manifest with the
# reason and the orchestrator skips it; anything expected and not built and not listed here fails.
$AllowedSkips = @{
    'local-windows' = @{
        # e.g. 'Maui/windows' = 'Windows App SDK workload not installed'
    }
    'local-linux'   = @{
    }
    'local-macos'   = @{
    }
    'ci-windows'    = @{
    }
    'ci-linux'      = @{
    }
    'ci-macos'      = @{
    }
}

# How each host is built. Kind: 'publish' (framework-dependent, shared by all variants) or 'aot' (Native AOT for the
# current RID). Output is the file name inside the output directory; '{exe}' expands to '.exe' on Windows.
$HostBuilds = [ordered]@{
    'Console' = @{ Project = 'tests/hosts/LockFob.Host.Console/LockFob.Host.Console.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Console.dll' }
    'Aot'     = @{ Project = 'tests/LockFob.AotSmoke/LockFob.AotSmoke.csproj'; Kind = 'aot'; Output = 'LockFob.AotSmoke{exe}' }
    'Worker'  = @{ Project = 'tests/hosts/LockFob.Host.Worker/LockFob.Host.Worker.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Worker.dll' }
    'AspNetCore' = @{ Project = 'tests/hosts/LockFob.Host.AspNetCore/LockFob.Host.AspNetCore.csproj'; Kind = 'publish'; Output = 'LockFob.Host.AspNetCore.dll' }
}
# ---------------------------------------------------------------------------------------------------------------

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$hostsDir = Join-Path $root 'artifacts/hosts'
$manifestPath = Join-Path $hostsDir 'manifest.json'

if (-not $Environment) {
    $os = if ($IsWindows) { 'windows' } elseif ($IsMacOS) { 'macos' } else { 'linux' }
    $Environment = if ($env:CI -eq 'true') { "ci-$os" } else { "local-$os" }
}
$expected = @($ExpectedHosts[$Environment])
$skips = $AllowedSkips[$Environment]
$onlyHosts = @($Only | ForEach-Object { $_ -split ',' } | Where-Object { $_ } | ForEach-Object { $_.Trim() })
foreach ($h in $onlyHosts) {
    if (-not $HostBuilds.Contains($h)) { throw "Unknown host '$h' in -Only (known: $($HostBuilds.Keys -join ', '))." }
}
Write-Host "Environment: $Environment; configuration: $Configuration"

function Get-Rid {
    $info = & dotnet --info 2>$null
    $line = $info | Where-Object { $_ -match '^\s*RID:\s*(\S+)' } | Select-Object -First 1
    if ($line -and $line -match '^\s*RID:\s*(\S+)') { return $Matches[1] }
    $os = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
    return "$os-$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant())"
}

function Invoke-HostBuild([string]$name, [hashtable]$spec, [string]$outDir) {
    if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
    $project = Join-Path $root $spec.Project
    $exe = if ($IsWindows) { '.exe' } else { '' }
    $output = Join-Path $outDir ($spec.Output -replace '\{exe\}', $exe)
    $savedPath = $env:PATH
    try {
        if ($spec.Kind -eq 'aot') {
            $rid = Get-Rid
            if ($IsWindows) {
                # The ILCompiler locates the native toolchain with vswhere.
                $env:PATH = "$env:PATH$([IO.Path]::PathSeparator)${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
            }
            Write-Host "==> $name : dotnet publish (Native AOT, $rid) -> $outDir"
            & dotnet publish $project -c $Configuration -r $rid -o $outDir --nologo | Out-Host
        }
        else {
            Write-Host "==> $name : dotnet publish -> $outDir"
            & dotnet publish $project -c $Configuration -o $outDir --nologo | Out-Host
        }
        $code = $LASTEXITCODE
    }
    finally {
        $env:PATH = $savedPath
    }
    if ($code -ne 0) { return @{ Status = 'failed'; Path = $null; Reason = "dotnet publish exited with code $code" } }
    if (-not (Test-Path $output)) { return @{ Status = 'failed'; Path = $null; Reason = "build output not found: $output" } }
    $rel = [IO.Path]::GetRelativePath($root, $output) -replace '\\', '/'
    return @{ Status = 'built'; Path = $rel; Reason = $null }
}

# Rows of hosts not selected by -Only are kept from the previous manifest.
$rows = [System.Collections.Generic.List[object]]::new()
if ($onlyHosts.Count -gt 0 -and (Test-Path $manifestPath)) {
    $previous = Get-Content -Raw $manifestPath | ConvertFrom-Json
    if ($previous.environment -eq $Environment) {
        foreach ($r in $previous.hosts) {
            if ($onlyHosts -notcontains $r.host) {
                $rows.Add([ordered]@{ host = $r.host; variant = $r.variant; status = $r.status; path = $r.path; reason = $r.reason })
            }
        }
    }
    else {
        Write-Warning "Previous manifest is for '$($previous.environment)', not '$Environment'; its rows are discarded."
    }
}

$buildFailed = $false
$results = @{}   # host -> build result (one build per host; variants share it)
foreach ($id in $expected) {
    $hostName, $variant = $id -split '/', 2
    if ($onlyHosts.Count -gt 0 -and $onlyHosts -notcontains $hostName) { continue }
    if ($skips.Contains($id)) {
        Write-Host "==> $id : skipped ($($skips[$id]))"
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'skipped'; path = $null; reason = $skips[$id] })
        continue
    }
    if (-not $HostBuilds.Contains($hostName)) {
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'failed'; path = $null; reason = "no build definition for $hostName in test-hosts.ps1" })
        $buildFailed = $true
        continue
    }
    if (-not $results.ContainsKey($hostName)) {
        $spec = $HostBuilds[$hostName]
        # Shared-build hosts publish once into the directory of the first variant built.
        try {
            $results[$hostName] = Invoke-HostBuild $hostName $spec (Join-Path $hostsDir "$hostName/$variant")
        }
        catch {
            $results[$hostName] = @{ Status = 'failed'; Path = $null; Reason = "build threw: $($_.Exception.Message)" }
        }
    }
    $res = $results[$hostName]
    if ($res.Status -ne 'built') { $buildFailed = $true; Write-Warning "$id : $($res.Reason)" }
    $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = $res.Status; path = $res.Path; reason = $res.Reason })
}

New-Item -ItemType Directory -Force $hostsDir | Out-Null
$manifest = [ordered]@{ schema = 1; environment = $Environment; hosts = $rows.ToArray() }
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $manifestPath -Encoding utf8NoBOM
Write-Host "Manifest: $manifestPath"
foreach ($r in $rows) { Write-Host ("  {0,-28} {1,-8} {2}" -f "$($r.host)/$($r.variant)", $r.status, ($r.reason ?? $r.path)) }

$testFailed = $false
if (-not $NoTest) {
    Write-Host "==> dotnet test --project tests/LockFob.Tests.Hosts -c $Configuration"
    & dotnet test --project (Join-Path $root 'tests/LockFob.Tests.Hosts') -c $Configuration
    $testFailed = $LASTEXITCODE -ne 0
}

if ($buildFailed) { Write-Host 'FAILED: one or more host builds failed.' -ForegroundColor Red }
if ($testFailed) { Write-Host 'FAILED: host tests failed.' -ForegroundColor Red }
if ($buildFailed -or $testFailed) { exit 1 }
Write-Host 'Host tests: OK' -ForegroundColor Green
exit 0
