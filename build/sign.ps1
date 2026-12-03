#Requires -Version 7
<#
.SYNOPSIS
  Code-signs LockFob release artifacts. Does nothing (and succeeds) when no certificate is configured.

.DESCRIPTION
  Only certificates in the Windows certificate store (CurrentUser\My or LocalMachine\My) are supported, selected by
  thumbprint. The script never handles passwords or key material. Other signing setups (PFX, HSM, Azure Trusted
  Signing / Key Vault) are owner decisions that are still pending; they must never pass secrets on command lines.

  Environment:
    LOCKFOB_SIGN_CERT_THUMBPRINT   SHA-1 or SHA-256 thumbprint of the signing certificate (spaces allowed)
    LOCKFOB_SIGN_TIMESTAMP_URL     optional RFC 3161 server (default http://timestamp.digicert.com)

  Stages:
    Assemblies  Authenticode-signs every LockFob.dll under -BinDir.
    Packages    'dotnet nuget sign' on every .nupkg in -Artifacts, then verifies the NuGet signatures and that
                each lib/*/LockFob.dll inside the .nupkg carries a valid Authenticode signature. Symbols packages
                (.snupkg) are left unsigned.
    All         Assemblies -> removes existing .nupkg/.snupkg files from -Artifacts -> 'dotnet pack --no-build'
                (packs the signed bin copies) -> Packages.

.PARAMETER SelfTest  Checks the composed command-line arguments without a certificate or executing anything.
#>
[CmdletBinding()]
param(
    [string]$Artifacts = 'artifacts',
    [string]$Project = (Join-Path (Join-Path $PSScriptRoot '..') 'src/LockFob/LockFob.csproj'),
    [string]$BinDir = (Join-Path (Join-Path $PSScriptRoot '..') 'src/LockFob/bin/Release'),
    [ValidateSet('Assemblies', 'Packages', 'All')][string]$Stage = 'All',
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'

function Get-NuGetSignArguments([string]$PackagePath, [string]$Sha256Fingerprint, [string]$Timestamp) {
    return @('nuget', 'sign', $PackagePath, '--certificate-fingerprint', $Sha256Fingerprint,
        '--certificate-store-name', 'My', '--timestamper', $Timestamp, '--overwrite')
}
function Get-SignablePackages([string]$Dir) {
    # Only .nupkg is signed; symbols packages (.snupkg) are left unsigned.
    return @(Get-ChildItem -Path $Dir -Recurse -File | Where-Object { $_.Extension -eq '.nupkg' })
}
function Get-PackArguments([string]$ProjectPath, [string]$OutputDir) {
    return @('pack', $ProjectPath, '-c', 'Release', '--no-build', '-o', $OutputDir)
}

if ($SelfTest) {
    $a = Get-NuGetSignArguments 'p.nupkg' 'ABCD' 'http://ts'
    if (($a -join ' ') -ne 'nuget sign p.nupkg --certificate-fingerprint ABCD --certificate-store-name My --timestamper http://ts --overwrite') { throw "nuget sign args wrong: $($a -join ' ')" }
    $p = Get-PackArguments 'x.csproj' 'out'
    if (($p -join ' ') -ne 'pack x.csproj -c Release --no-build -o out') { throw "pack args wrong: $($p -join ' ')" }
    if (($a -join ' ') -match 'password|pfx') { throw 'secrets in args' }
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('lockfob-signtest-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $tmp | Out-Null
    try {
        foreach ($n in 'a.nupkg', 'a.snupkg', 'b.txt') { Set-Content -Path (Join-Path $tmp $n) -Value 'x' }
        $sel = @(Get-SignablePackages $tmp)
        if ($sel.Count -ne 1 -or $sel[0].Name -ne 'a.nupkg') { throw "package selection wrong: $($sel.Name -join ',') (expected only a.nupkg)" }
    } finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
    Write-Host 'sign.ps1 self-test passed.'
    exit 0
}

$thumb = $env:LOCKFOB_SIGN_CERT_THUMBPRINT
if ([string]::IsNullOrWhiteSpace($thumb)) {
    Write-Host 'signing skipped: no certificate configured (set LOCKFOB_SIGN_CERT_THUMBPRINT to a certificate-store thumbprint).'
    exit 0
}
if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { throw 'Signing requires Windows (certificate store, Authenticode).' }
$timestamp = if ($env:LOCKFOB_SIGN_TIMESTAMP_URL) { $env:LOCKFOB_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }

function Get-SigningCertificate {
    $wanted = ($thumb -replace '[\s:]', '').ToUpperInvariant()
    foreach ($store in 'Cert:\CurrentUser\My', 'Cert:\LocalMachine\My') {
        foreach ($c in (Get-ChildItem $store -ErrorAction SilentlyContinue)) {
            $sha1 = $c.GetCertHashString().ToUpperInvariant()
            $sha256 = $c.GetCertHashString([System.Security.Cryptography.HashAlgorithmName]::SHA256).ToUpperInvariant()
            if ($wanted -eq $sha1 -or $wanted -eq $sha256) { return $c }
        }
    }
    throw 'The configured certificate thumbprint was not found in the certificate stores.'
}

function Invoke-Dotnet([string[]]$DotnetArgs) {
    $out = & dotnet @DotnetArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        $out | ForEach-Object { Write-Host $_ }
        throw "dotnet $($DotnetArgs[0]) $($DotnetArgs[1]) failed (exit $LASTEXITCODE)."
    }
}

function Assert-PackagedAssembliesSigned([System.IO.FileInfo]$nupkg) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $work = Join-Path ([System.IO.Path]::GetTempPath()) ('lockfob-sign-' + [Guid]::NewGuid().ToString('N'))
    try {
        [System.IO.Compression.ZipFile]::ExtractToDirectory($nupkg.FullName, $work)
        $dlls = @(Get-ChildItem -Path (Join-Path $work 'lib') -Recurse -Filter 'LockFob.dll')
        if ($dlls.Count -eq 0) { throw "No lib/*/LockFob.dll in $($nupkg.Name)." }
        foreach ($d in $dlls) {
            $s = Get-AuthenticodeSignature -FilePath $d.FullName
            if ($s.Status -ne 'Valid') { throw "Packaged $($d.Directory.Name)/LockFob.dll has no valid Authenticode signature ($($s.Status))." }
        }
        Write-Host "Packaged assemblies in $($nupkg.Name) carry valid Authenticode signatures."
    } finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
}

function Sign-Assemblies($cert) {
    $dlls = @(Get-ChildItem -Path $BinDir -Recurse -Filter 'LockFob.dll')
    if ($dlls.Count -eq 0) { throw "No LockFob.dll found under '$BinDir'. Build in Release first." }
    foreach ($dll in $dlls) {
        $r = Set-AuthenticodeSignature -FilePath $dll.FullName -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $timestamp
        if ($r.Status -ne 'Valid') { throw "Authenticode signing failed for $($dll.Directory.Name)/$($dll.Name): $($r.Status) $($r.StatusMessage)" }
        Write-Host "Authenticode-signed $($dll.Directory.Name)/$($dll.Name)"
    }
}

function Sign-Packages($cert) {
    $sha256 = $cert.GetCertHashString([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $packages = @(Get-SignablePackages $Artifacts)
    if ($packages.Count -eq 0) { throw "No .nupkg found in '$Artifacts'." }
    foreach ($p in $packages) {
        Invoke-Dotnet (Get-NuGetSignArguments $p.FullName $sha256 $timestamp)
        Invoke-Dotnet @('nuget', 'verify', '--signatures', $p.FullName)
        Write-Host "Package-signed and verified $($p.Name)"
        Assert-PackagedAssembliesSigned $p
    }
}

$cert = Get-SigningCertificate
if ($Stage -eq 'Assemblies') { Sign-Assemblies $cert }
elseif ($Stage -eq 'Packages') { Sign-Packages $cert }
else {
    Sign-Assemblies $cert
    # Remove stale packages first so Sign-Packages only sees packages built from the current sources.
    if (Test-Path $Artifacts) {
        Get-ChildItem -Path $Artifacts -Recurse -File | Where-Object { $_.Extension -in '.nupkg', '.snupkg' } | Remove-Item -Force
    }
    Invoke-Dotnet (Get-PackArguments $Project $Artifacts)
    Sign-Packages $cert
}
