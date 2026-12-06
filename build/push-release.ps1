#Requires -Version 7
<#
.SYNOPSIS
  Pushes the release tag v<version> and the branch release/v<version> that build/release.ps1 created, to origin.

.DESCRIPTION
  The version is the one set in src/LockFob/LockFob.csproj, as in build/release.ps1 and build/publish.ps1. Run it after
  build/publish.ps1 has published that version. Before pushing it checks that:
    - the tag v<version> and the branch release/v<version> exist locally and point at the same commit;
    - that commit is part of origin/main's history (the release was built from merged code);
    - the version is published on nuget.org (if not, it warns and asks, even with -Yes);
    - neither ref exists on origin pointing at another commit (an existing ref at the same commit is skipped).
  It lists what will be pushed and asks for confirmation unless -Yes. Nothing is ever force-pushed.

.PARAMETER Version
  The version whose refs to push. Default: the version set in src/LockFob/LockFob.csproj.

.PARAMETER Yes
  Do not ask for confirmation (the nuget.org check still asks when the version is not published).

.PARAMETER DryRun
  Run every check and show what would be pushed (git push --dry-run), without pushing.

.EXAMPLE
  pwsh build/push-release.ps1
#>
[CmdletBinding()]
param([string]$Version, [switch]$Yes, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src/LockFob/LockFob.csproj'

function Invoke-Git([string[]]$GitArgs) {
    $out = & git -C $root @GitArgs 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') failed: $out" }
    return $out
}

# Version and refs
$version = $Version
if (-not $version) {
    $version = (& dotnet msbuild $project -getProperty:Version -p:TargetFramework=net10.0).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the version from src/LockFob/LockFob.csproj.' }
}
$tag = "v$version"
$branch = "release/v$version"
$refs = [ordered]@{ "refs/tags/$tag" = $null; "refs/heads/$branch" = $null }
foreach ($ref in @($refs.Keys)) {
    # ^{commit} peels an annotated tag to its commit.
    $sha = (& git -C $root rev-parse --verify --quiet "$ref^{commit}") | Select-Object -First 1
    if ($LASTEXITCODE -ne 0 -or -not $sha) {
        throw "$ref does not exist locally. build/release.ps1 creates it after a signed release build of $version from a clean tree."
    }
    $refs[$ref] = $sha.Trim()
}
$commit = $refs["refs/tags/$tag"]
if ($refs["refs/heads/$branch"] -ne $commit) {
    throw "$tag ($($commit.Substring(0, 7))) and $branch ($($refs["refs/heads/$branch"].Substring(0, 7))) point at different commits."
}
Write-Host "Version ${version}: $tag and $branch at $commit"

# The release commit must be merged
Invoke-Git @('fetch', '--quiet', 'origin') | Out-Null
& git -C $root merge-base --is-ancestor $commit origin/main
if ($LASTEXITCODE -ne 0) { throw "$commit is not in origin/main's history: merge the release's changes into main first." }

# Published on nuget.org?
$published = @()
try {
    $published = @((Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/alliedbits.lockfob/index.json').versions)
} catch {
    Write-Warning "Could not read the published versions from nuget.org: $($_.Exception.Message)"
}
if ($published -notcontains $version.ToLowerInvariant()) {
    Write-Warning "AlliedBits.LockFob $version is not published on nuget.org (yet); build/publish.ps1 publishes it."
    if (-not $DryRun) {
        $answer = Read-Host 'Push the release refs anyway? [y/N]'
        if ($answer -ne 'y') { Write-Host 'Cancelled; nothing was pushed.'; exit 1 }
    }
}

# What origin already has
$toPush = [System.Collections.Generic.List[string]]::new()
foreach ($ref in $refs.Keys) {
    $remote = (Invoke-Git @('ls-remote', 'origin', $ref)) | Where-Object { $_ } | Select-Object -First 1
    if (-not $remote) {
        $toPush.Add($ref)
        continue
    }
    # For a tag, ls-remote lists the tag object; ^{} (when present) is the commit an annotated tag points at.
    $peeled = (Invoke-Git @('ls-remote', 'origin', "$ref^{}")) | Where-Object { $_ } | Select-Object -First 1
    $remoteCommit = (($peeled ? $peeled : $remote) -split '\s+')[0]
    if ($remoteCommit -ne $commit) {
        throw "$ref already exists on origin at $($remoteCommit.Substring(0, 7)), not at $($commit.Substring(0, 7)); it is not overwritten."
    }
    Write-Host "$ref is already on origin at the same commit; skipped."
}
if ($toPush.Count -eq 0) {
    Write-Host 'Nothing to push.'
    exit 0
}

Write-Host ''
Write-Host 'To be pushed to origin:'
$toPush | ForEach-Object { Write-Host "  $_" }
Write-Host ''
if ($DryRun) {
    $out = & git -C $root push --dry-run origin @toPush 2>&1
    $out | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) { throw 'git push --dry-run failed.' }
    Write-Host 'Dry run: nothing was pushed.'
    exit 0
}
if (-not $Yes) {
    $answer = Read-Host 'Push? [y/N]'
    if ($answer -ne 'y') { Write-Host 'Cancelled; nothing was pushed.'; exit 1 }
}
$out = & git -C $root push origin @toPush 2>&1
$out | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw 'git push failed.' }
Write-Host "Pushed $($toPush -join ' and ')."
