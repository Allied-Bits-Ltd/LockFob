#Requires -Version 7
<#
.SYNOPSIS
  Builds the release package of AlliedBits.LockFob: strong-name signed with the private release key, checked, and
  Authenticode- and NuGet-signed. build/publish.ps1 uploads the result.

.DESCRIPTION
  Windows only (sn.exe, the certificate store). Steps:
    1. Refuses a working tree with uncommitted changes or untracked files (unless -Dirty): the package records the
       commit it was built from.
    2. Checks that the private key pair matches the committed public key (build/LockFob.public.snk).
    3. Deletes src/LockFob/bin/Release and obj/Release, then builds src/LockFob in Release with the private key.
    4. Verifies the full strong-name signature of every LockFob.dll with sn.exe -vf.
    5. Signs and packs with build/sign.ps1 -Stage All (needs LOCKFOB_SIGN_CERT_THUMBPRINT; with a hardware token,
       unlock it first), or only packs with -NoSign.
    6. Checks the package with build/verify-package.ps1.
    7. After a signed run from a clean tree, creates the local branch release/v<version> and the tag v<version> at
       the built commit unless they exist. Nothing is pushed.

  The package goes to artifacts/release/<version>/. The script never handles passwords; the key file is passed to
  MSBuild by path only.

.PARAMETER KeyFile
  The private strong-name key pair. Default: $env:LOCKFOB_RELEASE_KEY, else ~/.lockfob/LockFob.release.snk.

.PARAMETER Dirty
  Allow uncommitted changes (the package's commit will not match its contents; no branch or tag is created).

.PARAMETER NoSign
  Skip Authenticode and NuGet signing (for local checks; publish.ps1 refuses unsigned packages).
#>
[CmdletBinding()]
param([string]$KeyFile, [switch]$Dirty, [switch]$NoSign)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'StrongName.ps1')

if (-not $IsWindows) { throw 'release.ps1 runs on Windows (sn.exe, Authenticode, the certificate store).' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src/LockFob/LockFob.csproj'

function Invoke-Checked([string]$What, [scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit $LASTEXITCODE)." }
}

# Version and commit
$version = (& dotnet msbuild $project -getProperty:Version -p:TargetFramework=net10.0).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the version from src/LockFob/LockFob.csproj.' }
$commit = (& git -C $root rev-parse HEAD).Trim()
$changes = @(& git -C $root status --porcelain --untracked-files=normal)
if ($changes.Count -gt 0 -and -not $Dirty) {
    throw "The working tree has uncommitted changes or untracked files, so the package would not match commit $commit. Commit them or use -Dirty."
}
$out = Join-Path $root "artifacts/release/$version"
Write-Host "Version $version, commit $commit, output $out"

# The private key must be the release key
if (-not $KeyFile) {
    $KeyFile = if ($env:LOCKFOB_RELEASE_KEY) { $env:LOCKFOB_RELEASE_KEY } else { Join-Path $HOME '.lockfob/LockFob.release.snk' }
}
if (-not (Test-Path $KeyFile)) { throw "Release key not found at $KeyFile (set -KeyFile or LOCKFOB_RELEASE_KEY)." }
$KeyFile = (Resolve-Path $KeyFile).Path
$expected = [System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'LockFob.public.snk'))
$actual = Get-StrongNamePublicKeyFromKeyPair ([System.IO.File]::ReadAllBytes($KeyFile))
if (-not [System.Linq.Enumerable]::SequenceEqual($expected, $actual)) {
    throw "The key pair at $KeyFile does not match the committed public key build/LockFob.public.snk."
}
Write-Host "Release key matches the committed public key (token $(Get-PublicKeyToken $expected))."

$sn = Get-ChildItem "${env:ProgramFiles(x86)}\Microsoft SDKs\Windows\*\bin\NETFX * Tools\x64\sn.exe", "${env:ProgramFiles(x86)}\Microsoft SDKs\Windows\*\bin\NETFX * Tools\sn.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $sn) { throw 'sn.exe not found (install the .NET Framework developer pack / Windows SDK tools).' }

# Clean build with the private key
foreach ($d in 'bin/Release', 'obj/Release') {
    $p = Join-Path $root "src/LockFob/$d"
    if (Test-Path $p) { Remove-Item -Recurse -Force $p }
}
Invoke-Checked 'The build' { dotnet build $project -c Release "-p:LockFobKeyFile=$KeyFile" -p:ContinuousIntegrationBuild=true -nologo }

$dlls = @(Get-ChildItem (Join-Path $root 'src/LockFob/bin/Release') -Recurse -Filter 'LockFob.dll')
if ($dlls.Count -ne 2) { throw "Expected LockFob.dll for 2 target frameworks, found $($dlls.Count)." }
foreach ($dll in $dlls) {
    $r = & $sn.FullName -q -vf $dll.FullName 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$($dll.Directory.Name)/LockFob.dll has no valid full strong-name signature: $r" }
    Write-Host "Strong-name signature verified: $($dll.Directory.Name)/LockFob.dll"
}

# Sign and pack
if (Test-Path $out) { Get-ChildItem $out -File | Where-Object { $_.Extension -in '.nupkg', '.snupkg' } | Remove-Item -Force }
New-Item -ItemType Directory -Force $out | Out-Null
if ($NoSign) {
    Invoke-Checked 'Packing' { dotnet pack $project -c Release --no-build -o $out -nologo }
    Write-Host 'The package is not signed (-NoSign).'
} else {
    if ([string]::IsNullOrWhiteSpace($env:LOCKFOB_SIGN_CERT_THUMBPRINT)) {
        throw 'LOCKFOB_SIGN_CERT_THUMBPRINT is not set; set it to the code-signing certificate thumbprint or use -NoSign.'
    }
    Invoke-Checked 'Signing' { pwsh -NoProfile -File (Join-Path $PSScriptRoot 'sign.ps1') -Stage All -Artifacts $out -Project $project }
}
Invoke-Checked 'Package verification' { pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Artifacts $out -Version $version }

# Mark the commit
if (-not $NoSign -and $changes.Count -eq 0) {
    & git -C $root show-ref --verify --quiet "refs/heads/release/v$version"
    if ($LASTEXITCODE -ne 0) { Invoke-Checked 'Creating the release branch' { git -C $root branch "release/v$version" $commit }; Write-Host "Created branch release/v$version" }
    & git -C $root show-ref --verify --quiet "refs/tags/v$version"
    if ($LASTEXITCODE -ne 0) { Invoke-Checked 'Creating the tag' { git -C $root tag "v$version" $commit }; Write-Host "Created tag v$version" }
}
Write-Host "The package is in $out"
