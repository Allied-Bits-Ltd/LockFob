<#
.SYNOPSIS
  Pack-time checks on the built .nupkg: nuspec metadata, dependency groups, no test-hook leftovers in any assembly,
  strong-name public key present and matching the release key.

.PARAMETER Artifacts
  Directory containing AlliedBits.LockFob.<version>.nupkg (default: artifacts).

.PARAMETER Version
  Defaults to the version of src/LockFob/LockFob.csproj.

.PARAMETER ExpectedPublicKeyToken
  Defaults to the token of the committed public key, build/LockFob.public.snk.
#>
[CmdletBinding()]
param([string]$Artifacts = 'artifacts', [string]$Version, [string]$ExpectedPublicKeyToken)
$ErrorActionPreference = 'Stop'
if (-not $Version) {
    # The version the project builds (src/LockFob/LockFob.csproj).
    $Version = (& dotnet msbuild (Join-Path $PSScriptRoot '../src/LockFob/LockFob.csproj') -getProperty:Version -p:TargetFramework=net10.0).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $Version) { throw 'Could not read the version from src/LockFob/LockFob.csproj.' }
}
if (-not $ExpectedPublicKeyToken) {
    . (Join-Path $PSScriptRoot 'StrongName.ps1')
    $ExpectedPublicKeyToken = Get-PublicKeyToken ([System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'LockFob.public.snk')))
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$nupkg = Get-Item -Path (Join-Path $Artifacts "AlliedBits.LockFob.$Version.nupkg") -ErrorAction SilentlyContinue
if (-not $nupkg) { throw "AlliedBits.LockFob.$Version.nupkg not found in '$Artifacts'." }
if (@(Get-ChildItem -Path $Artifacts -Filter 'AlliedBits.LockFob.*.nupkg').Count -gt 1) { throw "More than one AlliedBits.LockFob nupkg in '$Artifacts'; clean it first." }
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("lockfob-verify-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$failures = New-Object System.Collections.Generic.List[string]
try {
    [System.IO.Compression.ZipFile]::ExtractToDirectory($nupkg.FullName, $work)
    [xml]$nuspec = Get-Content -Raw (Join-Path $work 'AlliedBits.LockFob.nuspec')
    $m = $nuspec.package.metadata
    if ($m.id -ne 'AlliedBits.LockFob') { $failures.Add("id is '$($m.id)'") }
    if ($m.version -ne $Version) { $failures.Add("version is '$($m.version)'") }
    if ($m.license.InnerText -ne 'Apache-2.0') { $failures.Add("license expression is '$($m.license.InnerText)'") }
    if ($m.copyright -ne 'Copyright (c) Allied Bits Ltd.') { $failures.Add("copyright is '$($m.copyright)'") }
    if ($m.readme -ne 'README.md') { $failures.Add('readme missing') }
    # nuget.org shows the packed README on its own, without the repository: every image and link must be a full URL
    # (or an anchor in the README itself).
    $readmePath = Join-Path $work 'README.md'
    if (Test-Path $readmePath) {
        $readme = Get-Content -Raw $readmePath
        foreach ($match in [regex]::Matches($readme, '\]\(\s*<?([^)\s>]+)')) {
            $target = $match.Groups[1].Value
            if ($target -notmatch '^(https?://|#)') { $failures.Add("README has a relative link or image: $target") }
        }
        foreach ($match in [regex]::Matches($readme, '<img[^>]*\ssrc\s*=\s*["'']([^"'']+)')) {
            $target = $match.Groups[1].Value
            if ($target -notmatch '^https?://') { $failures.Add("README has a relative image: $target") }
        }
    }
    if ($m.icon -ne 'LockFob.png' -or -not (Test-Path (Join-Path $work 'LockFob.png'))) { $failures.Add('package icon LockFob.png missing') }
    if ($m.repository.url -ne 'https://github.com/Allied-Bits-Ltd/LockFob' -or $m.repository.type -ne 'git') { $failures.Add('repository info wrong') }
    $groups = @{}
    foreach ($g in $m.dependencies.group) { $groups[$g.targetFramework] = @($g.dependency | Where-Object { $_ } | ForEach-Object { $_.id } | Sort-Object) }
    foreach ($tfm in 'net11.0', 'net10.0') {
        if (-not $groups.ContainsKey($tfm) -or $groups[$tfm].Count -ne 0) { $failures.Add("$tfm dependency group must exist and be empty") }
    }
    $expected = @('Microsoft.Bcl.TimeProvider', 'System.Threading.Tasks.Extensions')
    if (-not $groups.ContainsKey('.NETStandard2.0') -or (($groups['.NETStandard2.0'] -join ',') -ne ($expected -join ','))) { $failures.Add('netstandard2.0 dependencies must be exactly ' + ($expected -join ', ')) }

    Add-Type -AssemblyName System.Reflection.Metadata
    $inspected = @()
    foreach ($dll in Get-ChildItem -Path (Join-Path $work 'lib') -Recurse -Filter 'LockFob.dll') {
        $tfm = $dll.Directory.Name
        $inspected += $tfm
        $stream = [System.IO.File]::OpenRead($dll.FullName)
        $pe = New-Object System.Reflection.PortableExecutable.PEReader($stream)
        try {
            $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $pkHandle = $md.GetAssemblyDefinition().PublicKey
            if ($pkHandle.IsNil) { $failures.Add("$tfm LockFob.dll is not strong-name signed") }
            elseif ($ExpectedPublicKeyToken) {
                $pk = $md.GetBlobBytes($pkHandle)
                $h = [System.Security.Cryptography.SHA1]::Create().ComputeHash($pk)
                $tok = ([BitConverter]::ToString([byte[]]($h[($h.Length - 1)..($h.Length - 8)])) -replace '-', '').ToLowerInvariant()
                if ($tok -ne $ExpectedPublicKeyToken.ToLowerInvariant()) { $failures.Add("$tfm public key token $tok does not match the expected one") }
            }
            $hitTokens = New-Object System.Collections.Generic.List[int]
            foreach ($th in $md.TypeDefinitions) {
                $t = $md.GetTypeDefinition($th)
                if ($md.GetString($t.Name) -ne 'TestHooks') { continue }
                foreach ($fh in $t.GetFields()) {
                    if ($md.GetString($md.GetFieldDefinition($fh).Name) -eq 'Handler') { $failures.Add("$tfm TestHooks.Handler field present") }
                }
                foreach ($mh in $t.GetMethods()) {
                    if ($md.GetString($md.GetMethodDefinition($mh).Name) -eq 'Hit') { $hitTokens.Add([System.Reflection.Metadata.Ecma335.MetadataTokens]::GetToken([System.Reflection.Metadata.EntityHandle]$mh)) }
                }
            }
            if ($hitTokens.Count -gt 0) {
                # Byte scan for 'call <token>' / 'callvirt <token>' in every method body (can only over-report).
                foreach ($mh in $md.MethodDefinitions) {
                    $def = $md.GetMethodDefinition($mh)
                    if ($def.RelativeVirtualAddress -eq 0) { continue }
                    $il = [System.Reflection.Metadata.PEReaderExtensions]::GetMethodBody($pe, [int]$def.RelativeVirtualAddress).GetILBytes()
                    foreach ($tok in $hitTokens) {
                        $tb = [BitConverter]::GetBytes($tok)
                        for ($i = 0; $i -le $il.Length - 5; $i++) {
                            if (($il[$i] -eq 0x28 -or $il[$i] -eq 0x6F) -and $il[$i+1] -eq $tb[0] -and $il[$i+2] -eq $tb[1] -and $il[$i+3] -eq $tb[2] -and $il[$i+4] -eq $tb[3]) {
                                $failures.Add("$tfm call to TestHooks.Hit in $($md.GetString($def.Name))")
                            }
                        }
                    }
                }
            }
            foreach ($rh in $md.MemberReferences) {
                if ($md.GetString($md.GetMemberReference($rh).Name) -eq 'Hit' -and $md.GetMemberReference($rh).Parent.Kind -eq 'TypeReference') { $failures.Add("$tfm external reference to a 'Hit' member") }
            }
            Write-Host "$tfm LockFob.dll: strong-named, no TestHooks call sites / Handler field"
        } finally { $pe.Dispose(); $stream.Dispose() }
    }
    if ((($inspected | Sort-Object) -join ',') -ne 'net10.0,net11.0,netstandard2.0') { $failures.Add('inspected assemblies must be exactly net11.0, net10.0 and netstandard2.0, got: ' + ($inspected -join ',')) }
} finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }

if ($failures.Count -gt 0) { $failures | ForEach-Object { Write-Error $_ -ErrorAction Continue }; exit 1 }
Write-Host "Package verification passed: $($nupkg.Name)"
