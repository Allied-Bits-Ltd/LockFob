<#
.SYNOPSIS
  Code-signs LockFob release artifacts. Does nothing (and succeeds) when no certificate is configured.

.DESCRIPTION
  Release flow:
    dotnet build src/LockFob -c Release
    pwsh build/sign.ps1 -Stage Assemblies                  # Authenticode-signs LockFob.dll (every TFM)
    dotnet pack src/LockFob -c Release --no-build -o artifacts
    pwsh build/sign.ps1 -Stage Packages -Artifacts artifacts  # 'dotnet nuget sign' on .nupkg / .snupkg
  (-Stage All, the default, runs both stages in one call for pipelines that already packed.)

  Certificate access comes only from the signing environment, never from this repository. Configure ONE of:
    LOCKFOB_SIGN_CERT_THUMBPRINT   SHA-256 (nuget) / SHA-1 (Authenticode) fingerprint of a certificate in the
                                   current user's or machine's certificate store (preferred: key never touches disk)
    LOCKFOB_SIGN_PFX_PATH          path to a .pfx, with the password in LOCKFOB_SIGN_PFX_PASSWORD
  Optional: LOCKFOB_SIGN_TIMESTAMP_URL (RFC 3161 server; default http://timestamp.digicert.com).
  The script never prints certificate paths' contents, passwords or fingerprints.

.PARAMETER Artifacts   Directory holding the .nupkg/.snupkg files (default: artifacts).
.PARAMETER BinDir      Directory holding LockFob build output per TFM (default: src/LockFob/bin/Release).
.PARAMETER Stage       Assemblies, Packages or All.
#>
[CmdletBinding()]
param(
    [string]$Artifacts = 'artifacts',
    [string]$BinDir = (Join-Path (Join-Path $PSScriptRoot '..') 'src/LockFob/bin/Release'),
    [ValidateSet('Assemblies', 'Packages', 'All')][string]$Stage = 'All'
)
$ErrorActionPreference = 'Stop'

$thumb = $env:LOCKFOB_SIGN_CERT_THUMBPRINT
$pfx = $env:LOCKFOB_SIGN_PFX_PATH
if ([string]::IsNullOrWhiteSpace($thumb) -and [string]::IsNullOrWhiteSpace($pfx)) {
    Write-Host 'signing skipped: no certificate configured (set LOCKFOB_SIGN_CERT_THUMBPRINT or LOCKFOB_SIGN_PFX_PATH).'
    exit 0
}
$timestamp = if ($env:LOCKFOB_SIGN_TIMESTAMP_URL) { $env:LOCKFOB_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }

function Get-SigningCertificate {
    if (-not [string]::IsNullOrWhiteSpace($pfx)) {
        $secure = if ($env:LOCKFOB_SIGN_PFX_PASSWORD) { ConvertTo-SecureString $env:LOCKFOB_SIGN_PFX_PASSWORD -AsPlainText -Force } else { New-Object System.Security.SecureString }
        return New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($pfx, $secure)
    }
    foreach ($store in 'Cert:\CurrentUser\My', 'Cert:\LocalMachine\My') {
        $c = Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $thumb.Replace(' ', '').ToUpperInvariant() } | Select-Object -First 1
        if ($c) { return $c }
    }
    throw 'The configured certificate thumbprint was not found in the certificate stores.'
}

if ($Stage -in 'Assemblies', 'All') {
    if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') { throw 'Authenticode signing of assemblies requires Windows.' }
    $cert = Get-SigningCertificate
    $dlls = Get-ChildItem -Path $BinDir -Recurse -Filter 'LockFob.dll'
    if (-not $dlls) { throw "No LockFob.dll found under '$BinDir'. Build in Release first." }
    foreach ($dll in $dlls) {
        $r = Set-AuthenticodeSignature -FilePath $dll.FullName -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $timestamp
        if ($r.Status -ne 'Valid') { throw "Authenticode signing failed for $($dll.Directory.Name)\$($dll.Name): $($r.Status)" }
        Write-Host "Authenticode-signed $($dll.Directory.Name)/$($dll.Name)"
    }
}

if ($Stage -in 'Packages', 'All') {
    $packages = Get-ChildItem -Path $Artifacts -Include '*.nupkg', '*.snupkg' -Recurse -File
    if (-not $packages) { throw "No .nupkg/.snupkg found in '$Artifacts'." }
    foreach ($p in $packages) {
        $signArgs = @('nuget', 'sign', $p.FullName, '--timestamper', $timestamp, '--overwrite')
        if (-not [string]::IsNullOrWhiteSpace($pfx)) {
            $signArgs += @('--certificate-path', $pfx)
            if ($env:LOCKFOB_SIGN_PFX_PASSWORD) { $signArgs += @('--certificate-password', $env:LOCKFOB_SIGN_PFX_PASSWORD) }
        } else {
            $signArgs += @('--certificate-fingerprint', $thumb.Replace(' ', ''))
        }
        & dotnet @args | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "dotnet nuget sign failed for $($p.Name) (exit $LASTEXITCODE)." }
        Write-Host "Package-signed $($p.Name)"
    }
}
