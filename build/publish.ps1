#Requires -Version 7
<#
.SYNOPSIS
  Uploads the signed AlliedBits.LockFob package made by build/release.ps1 to nuget.org.

.DESCRIPTION
  Publishes only the version set in src/LockFob/LockFob.csproj, only from artifacts/release/<version>/. Before
  anything is uploaded it checks the package (build/verify-package.ps1) and its NuGet signature, lists what will be
  pushed and asks for confirmation (unless -Yes). The symbols package (.snupkg) next to the .nupkg is pushed with it.

  The API key is never passed on a command line or read by this script: store it once, encrypted in your user
  NuGet.config, with
      dotnet nuget setapikey <key> --source https://api.nuget.org/v3/index.json
  A version that already exists on nuget.org is skipped and reported; nuget.org does not allow replacing it.
#>
[CmdletBinding()]
param([switch]$Yes)
$ErrorActionPreference = 'Stop'
$source = 'https://api.nuget.org/v3/index.json'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src/LockFob/LockFob.csproj'

$version = (& dotnet msbuild $project -getProperty:Version -p:TargetFramework=net10.0).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the version from src/LockFob/LockFob.csproj.' }
$dir = Join-Path $root "artifacts/release/$version"
$nupkg = Join-Path $dir "AlliedBits.LockFob.$version.nupkg"
if (-not (Test-Path $nupkg)) { throw "There is no package of version $version in $dir. Run build/release.ps1 first." }
$others = @(Get-ChildItem $dir -File | Where-Object { $_.Name -notin "AlliedBits.LockFob.$version.nupkg", "AlliedBits.LockFob.$version.snupkg" })
if ($others.Count -gt 0) { throw "Unexpected files in ${dir}: $($others.Name -join ', ')" }

& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Artifacts $dir -Version $version
if ($LASTEXITCODE -ne 0) { throw 'Package verification failed.' }
$v = & dotnet nuget verify --signatures $nupkg 2>&1
if ($LASTEXITCODE -ne 0) { $v | ForEach-Object { Write-Host $_ }; throw "$(Split-Path -Leaf $nupkg) is not signed or its signature is not valid." }

Write-Host ''
Write-Host "To be published to ${source}:"
Get-ChildItem $dir -File | ForEach-Object { Write-Host "  $($_.Name)" }
Write-Host ''
if (-not $Yes) {
    $answer = Read-Host 'Publish? [y/N]'
    if ($answer -ne 'y') { Write-Host 'Cancelled; nothing was published.'; exit 1 }
}

$log = & dotnet nuget push $nupkg --source $source --skip-duplicate 2>&1
$rc = $LASTEXITCODE
$log | ForEach-Object { Write-Host $_ }
if ($rc -ne 0) { throw 'Publishing failed. If no API key is stored, run: dotnet nuget setapikey <key> --source ' + $source }
if ($log -match 'already exists') { Write-Host "Version $version already exists on nuget.org; skipped." }
else { Write-Host "Published AlliedBits.LockFob $version." }
