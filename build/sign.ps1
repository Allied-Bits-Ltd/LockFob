#Requires -Version 7
<#
.SYNOPSIS
  Code-signs LockFob release artifacts through private signing commands kept outside the repository.

.DESCRIPTION
  This script decides what is signed and checks the result; it never signs anything itself and never handles
  passwords, tokens or key material. The signing is done by two private commands, each called with one file path:

    LOCKFOB_SIGN_PE_CMD     signs a PE file (Authenticode, timestamped). Default: C:\Tools\sign_pe.cmd
    LOCKFOB_SIGN_NUGET_CMD  signs a .nupkg (NuGet author signature, timestamped). Default: C:\Tools\sign_nuget.cmd

  They hold whatever the signing setup needs (certificate thumbprint, token unlocking, timestamp server) and are not
  part of this public repository. A command must exit with 0 when the file is signed. Like the owner's other release
  scripts, each file gets up to 5 attempts (timestamp servers and hardware tokens fail intermittently); after every
  attempt the signature is checked here.

  Checks after signing:
    PE files   Get-AuthenticodeSignature reports Valid, the signer is Allied Bits Ltd., and a timestamp is present.
    Packages   dotnet nuget verify --all passes with an Allied Bits Ltd. author signature and a timestamp, and each
               lib/*/LockFob.dll inside carries a valid Authenticode
               signature from Allied Bits Ltd.

  When neither command exists, the script prints "signing skipped" and exits 0, so unsigned builds still work;
  with -Require it fails instead (build/release.ps1 uses -Require).

  Stages:
    Assemblies  Signs every LockFob.dll under -BinDir.
    Packages    Signs every .nupkg in -Artifacts (symbols packages, .snupkg, are left unsigned).
    All         Assemblies -> removes existing .nupkg/.snupkg files from -Artifacts -> 'dotnet pack --no-build'
                (packs the signed bin copies) -> Packages.

.PARAMETER Require  Fail when the signing commands are not configured instead of skipping.
.PARAMETER SelfTest Checks the command resolution, the retry loop and the package selection with stand-in commands,
                    without a certificate.
#>
[CmdletBinding()]
param(
    [string]$Artifacts = 'artifacts',
    [string]$Project = (Join-Path (Join-Path $PSScriptRoot '..') 'src/LockFob/LockFob.csproj'),
    [string]$BinDir = (Join-Path (Join-Path $PSScriptRoot '..') 'src/LockFob/bin/Release'),
    [ValidateSet('Assemblies', 'Packages', 'All')][string]$Stage = 'All',
    [switch]$Require,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'

$MaxAttempts = 5
$ExpectedSigner = 'O=Allied Bits Ltd.'

function Resolve-SignCommand([string]$EnvValue, [string]$Default) {
    $path = if ([string]::IsNullOrWhiteSpace($EnvValue)) { $Default } else { $EnvValue }
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) { return (Resolve-Path -LiteralPath $path).Path }
    if (-not [string]::IsNullOrWhiteSpace($EnvValue)) { throw "The signing command '$EnvValue' does not exist." }
    return $null
}

# Runs the private command on one file until $Check accepts the result or the attempts run out. The command's output
# is shown only when every attempt failed.
function Invoke-SignCommand([string]$Command, [string]$File, [scriptblock]$Check, [int]$Attempts = $MaxAttempts, [int]$DelaySeconds = 5) {
    $log = [System.Collections.Generic.List[string]]::new()
    for ($i = 1; $i -le $Attempts; $i++) {
        $out = & $Command $File 2>&1
        $rc = $LASTEXITCODE
        $log.Add("--- attempt $i (exit code $rc)")
        $out | ForEach-Object { $log.Add("$_") }
        if ($rc -eq 0) {
            $problem = & $Check $File
            if (-not $problem) { return $i }
            $log.Add("check failed: $problem")
        }
        if ($i -lt $Attempts) { Start-Sleep -Seconds $DelaySeconds }
    }
    $log | ForEach-Object { Write-Host $_ }
    throw "Signing $(Split-Path -Leaf $File) failed after $Attempts attempts ($Command)."
}

function Get-SignablePackages([string]$Dir) {
    # Only .nupkg is signed; symbols packages (.snupkg) are left unsigned.
    return @(Get-ChildItem -Path $Dir -Recurse -File | Where-Object { $_.Extension -eq '.nupkg' })
}

function Get-PackArguments([string]$ProjectPath, [string]$OutputDir) {
    return @('pack', $ProjectPath, '-c', 'Release', '--no-build', '-o', $OutputDir)
}

# A problem with the file's Authenticode signature, or $null when it is valid, by Allied Bits Ltd. and timestamped.
function Test-PeSignature([string]$File) {
    $s = Get-AuthenticodeSignature -FilePath $File
    if ($s.Status -ne 'Valid') { return "signature status $($s.Status)" }
    if ($s.SignerCertificate.Subject -notlike "*$ExpectedSigner*") { return "unexpected signer $($s.SignerCertificate.Subject)" }
    if (-not $s.TimeStamperCertificate) { return 'no timestamp' }
    return $null
}

# A problem with the package's NuGet signature, or $null when it is valid, by Allied Bits Ltd. and timestamped.
# (dotnet nuget verify takes --all; -Signatures is nuget.exe's spelling.)
function Test-PackageSignature([string]$File) {
    $out = @(& dotnet nuget verify --all -v detailed $File 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) { return "dotnet nuget verify failed: $(($out | Where-Object { $_ -match 'error' } | Select-Object -First 2) -join ' ')" }
    $text = $out -join "`n"
    if ($text -notmatch '(?m)^Signature type: Author') { return 'no author signature' }
    if ($text -notmatch "Subject Name: [^`n]*$([regex]::Escape($ExpectedSigner))") { return 'the author signature is not by Allied Bits Ltd.' }
    if ($text -notmatch '(?m)^\s*Timestamp: ') { return 'no timestamp' }
    return $null
}

if ($SelfTest) {
    if (-not $IsWindows) { throw 'The self-test uses .cmd stand-ins and runs on Windows.' }
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('lockfob-signtest-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $tmp | Out-Null
    try {
        # A stand-in signing command that fails twice, then "signs" by writing a marker next to the file.
        $counter = Join-Path $tmp 'count.txt'
        $fake = Join-Path $tmp 'fake sign.cmd'
        Set-Content -Path $fake -Value @"
@echo off
set /a n=0
if exist "$counter" set /p n=<"$counter"
set /a n+=1
>"$counter" echo %n%
if %n% LSS 3 exit /b 1
>"%~1.signed" echo ok
exit /b 0
"@
        $target = Join-Path $tmp 'a file.dll'
        Set-Content -Path $target -Value 'x'
        $check = { param($f) if (Test-Path "$f.signed") { $null } else { 'not signed' } }
        $used = Invoke-SignCommand $fake $target $check -DelaySeconds 0
        if ($used -ne 3) { throw "retry loop wrong: signed on attempt $used, expected 3" }
        Remove-Item $counter, "$target.signed"
        $failed = $false
        try { Invoke-SignCommand $fake $target $check -Attempts 2 -DelaySeconds 0 *> $null } catch { $failed = $true }
        if (-not $failed) { throw 'retry loop must fail when every attempt fails' }

        if ((Resolve-SignCommand '' (Join-Path $tmp 'missing.cmd')) -ne $null) { throw 'a missing default command must resolve to nothing' }
        if ((Resolve-SignCommand '' $fake) -ne $fake) { throw 'an existing default command must resolve' }
        $threw = $false
        try { Resolve-SignCommand (Join-Path $tmp 'missing.cmd') $fake | Out-Null } catch { $threw = $true }
        if (-not $threw) { throw 'a configured command that does not exist must fail' }

        $p = Get-PackArguments 'x.csproj' 'out'
        if (($p -join ' ') -ne 'pack x.csproj -c Release --no-build -o out') { throw "pack args wrong: $($p -join ' ')" }
        $pk = Join-Path $tmp 'pk'
        New-Item -ItemType Directory $pk | Out-Null
        foreach ($n in 'a.nupkg', 'a.snupkg', 'b.txt') { Set-Content -Path (Join-Path $pk $n) -Value 'x' }
        $sel = @(Get-SignablePackages $pk)
        if ($sel.Count -ne 1 -or $sel[0].Name -ne 'a.nupkg') { throw "package selection wrong: $($sel.Name -join ',') (expected only a.nupkg)" }
    } finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
    Write-Host 'sign.ps1 self-test passed.'
    exit 0
}

$peCommand = Resolve-SignCommand $env:LOCKFOB_SIGN_PE_CMD $(if ($IsWindows) { 'C:\Tools\sign_pe.cmd' })
$nugetCommand = Resolve-SignCommand $env:LOCKFOB_SIGN_NUGET_CMD $(if ($IsWindows) { 'C:\Tools\sign_nuget.cmd' })
$needPe = $Stage -in 'Assemblies', 'All'
$needNuGet = $Stage -in 'Packages', 'All'
$missing = @()
if ($needPe -and -not $peCommand) { $missing += 'LOCKFOB_SIGN_PE_CMD (or C:\Tools\sign_pe.cmd)' }
if ($needNuGet -and -not $nugetCommand) { $missing += 'LOCKFOB_SIGN_NUGET_CMD (or C:\Tools\sign_nuget.cmd)' }
if ($missing.Count -gt 0) {
    if ($Require) { throw "Signing is not configured: $($missing -join ' and ') not found." }
    Write-Host "signing skipped: no signing command configured ($($missing -join ' and '))."
    exit 0
}
if (-not $IsWindows) { throw 'Signing requires Windows (Authenticode, the certificate store).' }
Write-Host "Signing commands: PE $(if ($peCommand) { $peCommand } else { '-' }); NuGet $(if ($nugetCommand) { $nugetCommand } else { '-' })"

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
            $problem = Test-PeSignature $d.FullName
            if ($problem) { throw "Packaged $($d.Directory.Name)/LockFob.dll: $problem." }
        }
        Write-Host "Packaged assemblies in $($nupkg.Name) carry valid, timestamped Authenticode signatures."
    } finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
}

function Sign-Assemblies {
    $dlls = @(Get-ChildItem -Path $BinDir -Recurse -Filter 'LockFob.dll')
    if ($dlls.Count -eq 0) { throw "No LockFob.dll found under '$BinDir'. Build in Release first." }
    foreach ($dll in $dlls) {
        $n = Invoke-SignCommand $peCommand $dll.FullName ${function:Test-PeSignature}
        Write-Host "Authenticode-signed $($dll.Directory.Name)/$($dll.Name) (attempt $n)"
    }
}

function Sign-Packages {
    $packages = @(Get-SignablePackages $Artifacts)
    if ($packages.Count -eq 0) { throw "No .nupkg found in '$Artifacts'." }
    foreach ($p in $packages) {
        $n = Invoke-SignCommand $nugetCommand $p.FullName ${function:Test-PackageSignature}
        Write-Host "Package-signed and verified $($p.Name) (attempt $n)"
        Assert-PackagedAssembliesSigned $p
    }
}

if ($Stage -eq 'Assemblies') { Sign-Assemblies }
elseif ($Stage -eq 'Packages') { Sign-Packages }
else {
    Sign-Assemblies
    # Remove stale packages first so Sign-Packages only sees packages built from the current sources.
    if (Test-Path $Artifacts) {
        Get-ChildItem -Path $Artifacts -Recurse -File | Where-Object { $_.Extension -in '.nupkg', '.snupkg' } | Remove-Item -Force
    }
    Invoke-Dotnet (Get-PackArguments $Project $Artifacts)
    Sign-Packages
}
