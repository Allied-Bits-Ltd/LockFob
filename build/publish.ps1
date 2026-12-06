#Requires -Version 7
<#
.SYNOPSIS
  Uploads the signed AlliedBits.LockFob package made by build/release.ps1 to nuget.org.

.DESCRIPTION
  Publishes only the version set in src/LockFob/LockFob.csproj, only from artifacts/release/<version>/. Before
  anything is uploaded it checks the package (build/verify-package.ps1) and its NuGet signature, lists what will be
  pushed and asks for confirmation (unless -Yes). The symbols package (.snupkg) next to the .nupkg is pushed with it.

  The API key is never passed on a command line or read by this script: store it once, encrypted in your user
  NuGet.config, with nuget.exe (the .NET CLI has no setapikey command):
      nuget setapikey <key> -Source https://api.nuget.org/v3/index.json
  The key must allow pushing new versions of AlliedBits.LockFob: on nuget.org its scope is "Push new packages and
  package versions" (or "Push only new package versions"), its packages or glob pattern include AlliedBits.LockFob,
  and its "Package Owner" is the account that owns the package (an organization, if the package belongs to one).
  A version that already exists on nuget.org is skipped and reported; nuget.org does not allow replacing it.

  The push itself is done with nuget.exe (found on PATH, or set LOCKFOB_NUGET_EXE), the tool that stored the key:
  `dotnet nuget push` did not get a usable key from what nuget.exe 7.0.1 stored (nuget.org answered 403 where
  nuget.exe, with the same stored key, got 409 for an existing version), so the script does not use it to push.

.PARAMETER CheckKey
  Only checks that nuget.org accepts the stored key for AlliedBits.LockFob, without publishing anything: pushes an
  already published version (from artifacts/release/<version>/, without symbols), which nuget.org answers with
  409 Conflict for an accepted key and 403 Forbidden for a rejected one.
#>
[CmdletBinding()]
param([switch]$Yes, [switch]$CheckKey)
$ErrorActionPreference = 'Stop'
$source = 'https://api.nuget.org/v3/index.json'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src/LockFob/LockFob.csproj'

# nuget.exe pushes (see the description: it reads the key it stored).
$nuget = if ($env:LOCKFOB_NUGET_EXE) { $env:LOCKFOB_NUGET_EXE } else { (Get-Command nuget -ErrorAction SilentlyContinue)?.Source }
if (-not $nuget -or -not (Test-Path $nuget)) {
    throw 'nuget.exe not found: put it on PATH or set LOCKFOB_NUGET_EXE (https://www.nuget.org/downloads).'
}

# Explains a failed push from its output (a 403 is a rejected key, not a missing one).
function Get-PushFailureMessage([string[]]$Log) {
    $text = $Log -join "`n"
    if ($text -match 'No API Key was provided|no API Key could be found') {
        return "No API key is stored for $source. Store it with: nuget setapikey <key> -Source $source"
    }
    if ($text -match '\b403\b|Forbidden') {
        return 'nuget.org rejected the stored API key for AlliedBits.LockFob (403). On nuget.org, check that the key has ' +
            'not expired, that its scope allows pushing new package versions, that its packages or glob pattern include ' +
            'AlliedBits.LockFob, and that its Package Owner is the account that owns the package; then store it again ' +
            "with: nuget setapikey <key> -Source $source"
    }
    return 'Publishing failed; see the output above.'
}

if ($CheckKey) {
    # Only a version that nuget.org already has is pushed: it cannot be published again (409 for an accepted key).
    $published = @((Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/alliedbits.lockfob/index.json').versions)
    $probe = Get-ChildItem (Join-Path $root 'artifacts/release') -Directory -ErrorAction SilentlyContinue |
        Where-Object { $published -contains $_.Name -and (Test-Path (Join-Path $_.FullName "AlliedBits.LockFob.$($_.Name).nupkg")) } |
        Select-Object -First 1
    if (-not $probe) {
        throw "No package of an already published version ($($published -join ', ')) in artifacts/release to check the key with."
    }
    $probePackage = Join-Path $probe.FullName "AlliedBits.LockFob.$($probe.Name).nupkg"
    Write-Host "Checking the stored API key by pushing the already published $($probe.Name) (nothing is published)..."
    $log = @(& $nuget push $probePackage -Source $source -SkipDuplicate -NoSymbols -NonInteractive 2>&1 | ForEach-Object { "$_" })
    $rc = $LASTEXITCODE
    if ($rc -eq 0 -and ($log -match 'already exists|Conflict')) {
        Write-Host 'The stored API key is accepted for AlliedBits.LockFob.'
        exit 0
    }
    $log | ForEach-Object { Write-Host $_ }
    throw (Get-PushFailureMessage $log)
}

$version = (& dotnet msbuild $project -getProperty:Version -p:TargetFramework=net10.0).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the version from src/LockFob/LockFob.csproj.' }
$dir = Join-Path $root "artifacts/release/$version"
$nupkg = Join-Path $dir "AlliedBits.LockFob.$version.nupkg"
if (-not (Test-Path $nupkg)) { throw "There is no package of version $version in $dir. Run build/release.ps1 first." }
$others = @(Get-ChildItem $dir -File | Where-Object { $_.Name -notin "AlliedBits.LockFob.$version.nupkg", "AlliedBits.LockFob.$version.snupkg" })
if ($others.Count -gt 0) { throw "Unexpected files in ${dir}: $($others.Name -join ', ')" }

& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Artifacts $dir -Version $version
if ($LASTEXITCODE -ne 0) { throw 'Package verification failed.' }
$v = & dotnet nuget verify --all $nupkg 2>&1
if ($LASTEXITCODE -ne 0) { $v | ForEach-Object { Write-Host $_ }; throw "$(Split-Path -Leaf $nupkg) is not signed or its signature is not valid." }

Write-Host ''
Write-Host "To be published to ${source}:"
Get-ChildItem $dir -File | ForEach-Object { Write-Host "  $($_.Name)" }
Write-Host ''
if (-not $Yes) {
    $answer = Read-Host 'Publish? [y/N]'
    if ($answer -ne 'y') { Write-Host 'Cancelled; nothing was published.'; exit 1 }
}

# nuget.exe pushes the .snupkg next to the .nupkg to the symbol server as well.
$log = & $nuget push $nupkg -Source $source -SkipDuplicate -NonInteractive 2>&1
$rc = $LASTEXITCODE
$log | ForEach-Object { Write-Host $_ }
if ($rc -ne 0) { throw (Get-PushFailureMessage @($log | ForEach-Object { "$_" })) }
if ($log -match 'already exists') { Write-Host "Version $version already exists on nuget.org; skipped." }
else { Write-Host "Published AlliedBits.LockFob $version." }
