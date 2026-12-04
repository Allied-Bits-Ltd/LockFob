#Requires -Version 7
# Copyright (c) Allied Bits Ltd.
# Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
<#
.SYNOPSIS
  Builds the LockFob host applications, writes artifacts/hosts/manifest.json and runs the host orchestrator tests.
.DESCRIPTION
  For the selected environment, builds or publishes every expected host variant to artifacts/hosts/<Host>/<Variant>/
  (Console variants share one build; WinForms/Wpf/Maui build one target framework per variant; ClassicAspNet is a site
  directory served by IIS Express; BlazorWasm is a published wwwroot opened in a headless browser), records each as
  built, failed (with reason) or skipped (allow-listed, with reason) in the manifest, then runs `dotnet test --project tests/LockFob.Tests.Hosts -c <Configuration>`.
  The manifest is written even when some builds failed; those rows then fail in the tests.
  Each manifest row carries a fingerprint of the host sources ($StampInputs) taken before building; the tests fail
  every row whose fingerprint no longer matches the sources ("host builds are stale").
  Exits non-zero if any build failed or the tests failed.
  -Environment defaults from the OS (local-windows|local-linux|local-macos); ci-* when $env:CI is 'true'.
  -Only builds just the named hosts; manifest rows of other hosts are kept from the previous manifest.
  -KeepResults writes the test results, diagnostic logs and each host's raw report JSON to artifacts/hosts-results/
  (always on when $env:CI is 'true'); build/test-remote.ps1 -Hosts uses it to fetch the results back.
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
    [switch]$KeepResults,
    [string[]]$Only
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------------------------------------------
# Expected host variants per environment ('Host/Variant'). Every expected variant must be built, or allow-listed below.
# BlazorWasm needs a browser (Edge, Chrome or Firefox) at run time: a machine without one fails in the tests
# ("no supported browser found"), unless an environment allow-lists the skip below.
$portable = @('Console/default', 'Console/servergc', 'Console/restricted-pool', 'Aot/default', 'Worker/default', 'AspNetCore/default',
    'BlazorWasm/default')
$windowsOnly = @('WinForms/net10', 'WinForms/net481', 'Wpf/net10', 'Wpf/net481', 'ClassicAspNet/net481', 'Maui/windows')
# Maui/android runs on an Android emulator; for now only the macOS test machine runs it.
$macOnly = @('Maui/maccatalyst', 'Maui/iossimulator', 'Maui/android')
$ExpectedHosts = @{
    'local-windows' = $portable + $windowsOnly
    'local-linux'   = $portable
    'local-macos'   = $portable + $macOnly
    'ci-windows'    = $portable + $windowsOnly
    'ci-linux'      = $portable
    'ci-macos'      = $portable + $macOnly
}

# Allow-listed skips per environment: 'Host/Variant' = 'reason'. A skipped row is written to the manifest with the
# reason and the orchestrator skips it; anything expected and not built and not listed here fails. For a host with a
# Prerequisite (see $HostBuilds) the entry applies only when the prerequisite is missing; the host is built otherwise.
$AllowedSkips = @{
    'local-windows' = @{
        # e.g. 'Maui/windows' = 'Windows App SDK workload not installed'
    }
    'local-linux'   = @{
    }
    'local-macos'   = @{
    }
    'ci-windows'    = @{
        'ClassicAspNet/net481' = 'IIS Express not installed on hosted runner'
    }
    'ci-linux'      = @{
    }
    'ci-macos'      = @{
        # Evidence (PR #1, first CI runs): the newest Xcode on macos-latest is 26.6, and the Mac Catalyst workload
        # (27.2.10000) requires Xcode 27.2, so the app cannot be built there. The skip applies only while the Maui
        # prerequisite reports Xcode too old; once the runner image has Xcode 27.2 the host is built and run again.
        # Whether the runner then provides the GUI session that `open` needs is still unverified.
        'Maui/maccatalyst' = 'Xcode on the hosted runner is older than the Mac Catalyst workload requires'
        # Same evidence for the iOS workload, which requires the same Xcode as the Mac Catalyst one.
        'Maui/iossimulator' = 'Xcode on the hosted runner is older than the iOS workload requires'
        # The CI job installs no Android workload or SDK: GitHub documents that its arm64 (Apple silicon) macOS runners
        # do not support nested virtualization, which the Android emulator needs. The skip applies only while the
        # prerequisite reports something missing.
        'Maui/android' = 'no Android emulator on the hosted macOS runner (no nested virtualization)'
    }
}

# How each host is built. Kind: 'publish' (framework-dependent, shared by all variants) or 'aot' (Native AOT for the
# current RID). Output is the file name inside the output directory; '{exe}' expands to '.exe' on Windows.
# Frameworks (optional) maps each variant to the target framework published for it: such hosts are built once per
# variant, into artifacts/hosts/<Host>/<Variant>/, instead of sharing one build. Outputs (optional) maps a variant to
# its own Output, and PublishArgs (optional) maps a variant to extra `dotnet publish` arguments.
# Kind 'site' is a classic ASP.NET site: the project is published into <dir>/bin, its generated <Output>.config
# (Web.config plus binding redirects) becomes <dir>/Web.config, SiteFiles are copied to <dir>, and the manifest path is
# the site directory <dir>.
# Kind 'wasm' is a Blazor WebAssembly app: the project is published to <dir> and the manifest path is the published
# static site <dir>/<Output> (wwwroot), which the orchestrator serves and opens in a headless browser.
# Prerequisite (optional) is a scriptblock, called with the variant, returning $null when that variant can be built and
# run here, else why not; such a variant is then skipped when allow-listed and fails otherwise. A prerequisite that
# cannot tell (its probe failed) throws: the variant then fails as "failed (probe error)", never skipped.
$HostBuilds = [ordered]@{
    'Console' = @{ Project = 'tests/hosts/LockFob.Host.Console/LockFob.Host.Console.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Console.dll' }
    'Aot'     = @{ Project = 'tests/LockFob.AotSmoke/LockFob.AotSmoke.csproj'; Kind = 'aot'; Output = 'LockFob.AotSmoke{exe}' }
    'Worker'  = @{ Project = 'tests/hosts/LockFob.Host.Worker/LockFob.Host.Worker.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Worker.dll' }
    'AspNetCore' = @{ Project = 'tests/hosts/LockFob.Host.AspNetCore/LockFob.Host.AspNetCore.csproj'; Kind = 'publish'; Output = 'LockFob.Host.AspNetCore.dll' }
    'WinForms' = @{ Project = 'tests/hosts/LockFob.Host.WinForms/LockFob.Host.WinForms.csproj'; Kind = 'publish'; Output = 'LockFob.Host.WinForms.exe'
                    Frameworks = @{ 'net10' = 'net10.0-windows'; 'net481' = 'net481' } }
    'Wpf'      = @{ Project = 'tests/hosts/LockFob.Host.Wpf/LockFob.Host.Wpf.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Wpf.exe'
                    Frameworks = @{ 'net10' = 'net10.0-windows'; 'net481' = 'net481' } }
    'ClassicAspNet' = @{ Project = 'tests/hosts/LockFob.Host.ClassicAspNet/LockFob.Host.ClassicAspNet.csproj'; Kind = 'site'
                         Output = 'LockFob.Host.ClassicAspNet.dll'; SiteFiles = @('Global.asax')
                         Prerequisite = {
                             # Only %ProgramFiles% is searched, as by IisExpressLauncher.
                             if ($IsWindows -and (Test-Path (Join-Path $env:ProgramFiles 'IIS Express/iisexpress.exe'))) { $null }
                             else { 'IIS Express not installed' }
                         } }
    # Maui/windows is an unpackaged WinUI exe carrying the Windows App SDK; Maui/maccatalyst is an .app bundle (no .pkg)
    # that MacAppLauncher starts with `open`; Maui/iossimulator is an .app bundle built (not published: no .ipa, no
    # signing) for the iOS Simulator, which SimulatorLauncher installs and runs with `xcrun simctl`; Maui/android is an
    # .apk signed with the SDK's debug key, which EmulatorLauncher installs and runs on an Android emulator with adb.
    'Maui'     = @{ Project = 'tests/hosts/LockFob.Host.Maui/LockFob.Host.Maui.csproj'; Kind = 'publish'; Output = 'LockFob.Host.Maui.exe'
                    Frameworks = @{ 'windows' = 'net10.0-windows10.0.19041.0'; 'maccatalyst' = 'net10.0-maccatalyst'; 'iossimulator' = 'net10.0-ios'; 'android' = 'net10.0-android' }
                    Outputs = @{ 'maccatalyst' = 'LockFob.Host.Maui.app'; 'iossimulator' = 'LockFob.Host.Maui.app'; 'android' = 'com.alliedbits.lockfob.host.maui-Signed.apk' }
                    PublishArgs = @{ 'maccatalyst' = @('-p:CreatePackage=false') }
                    Prerequisite = {
                        param($variant)
                        if ($variant -eq 'windows') { return $null }
                        if ($variant -eq 'android') {
                            $workloads = (& dotnet workload list 2>$null) -join "`n"
                            if ($LASTEXITCODE -ne 0) { throw "dotnet workload list exited with code $LASTEXITCODE" }
                            if ($workloads -notmatch '(?m)^\s*(maui-android|android|maui)\s') { return 'the Android workload (maui-android) is not installed' }
                            $sdk = Get-AndroidSdk
                            if (-not $sdk) { return 'Android SDK not found (ANDROID_HOME, ANDROID_SDK_ROOT or the default location)' }
                            foreach ($tool in 'platform-tools/adb', 'emulator/emulator') {
                                if (-not (Test-Path (Join-Path $sdk $tool))) { return "Android SDK at $sdk has no $tool" }
                            }
                            $abi = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64-v8a' } else { 'x86_64' }
                            if (-not (Get-ChildItem -Path (Join-Path $sdk 'system-images') -Directory -Recurse -Depth 2 -Filter $abi -ErrorAction SilentlyContinue)) {
                                return "no $abi Android system image in $sdk/system-images"
                            }
                            return $null
                        }
                        $platform = if ($variant -eq 'maccatalyst') { 'Mac Catalyst' } else { 'iOS' }
                        $workloads = (& dotnet workload list 2>$null) -join "`n"
                        if ($LASTEXITCODE -ne 0) { throw "dotnet workload list exited with code $LASTEXITCODE" }
                        $pattern = if ($variant -eq 'maccatalyst') { '(?m)^\s*(maui-maccatalyst|maccatalyst|maui)\s' } else { '(?m)^\s*(maui-ios|ios|maui)\s' }
                        if ($workloads -notmatch $pattern) { return "the $platform workload (maui-$(if ($variant -eq 'maccatalyst') { 'maccatalyst' } else { 'ios' })) is not installed" }
                        # The workloads refuse to build with an older Xcode ("This version of .NET for MacCatalyst
                        # (27.2.10000) requires Xcode 27.2"; the iOS one likewise). Raise $MinXcode when they move on.
                        $MinXcode = [version]'27.2'
                        $xcode = (& xcodebuild -version 2>$null) -join "`n"
                        if ($LASTEXITCODE -ne 0 -or $xcode -notmatch '(?m)^Xcode (\d+(?:\.\d+)+)') { throw "xcodebuild -version failed: $xcode" }
                        $installed = [version]$Matches[1]
                        if ($installed -lt $MinXcode) { return "Xcode $installed is older than the $MinXcode the $platform workload requires" }
                        if ($variant -eq 'iossimulator') {
                            $runtimes = (& xcrun simctl list runtimes available 2>$null) -join "`n"
                            if ($LASTEXITCODE -ne 0) { throw "xcrun simctl list runtimes exited with code $LASTEXITCODE" }
                            if ($runtimes -notmatch '(?m)^iOS ') { return 'no iOS Simulator runtime installed' }
                        }
                        $null
                    } }
    'BlazorWasm' = @{ Project = 'tests/hosts/LockFob.Host.BlazorWasm/LockFob.Host.BlazorWasm.csproj'; Kind = 'wasm'; Output = 'wwwroot' }
}

# Sources the host builds depend on (repository-relative files and directories). Their fingerprint (Get-SourceStamp) is
# written to every manifest row this run produces; the orchestrator recomputes it and fails every row built from
# other sources ("host builds are stale").
$StampInputs = @('src/LockFob', 'tests/LockFob.HostScenarios', 'tests/LockFob.AotSmoke', 'tests/hosts',
    'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json', 'build/test-hosts.ps1')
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

# On macOS, build with the newest Xcode installed in /Applications rather than whichever one `xcode-select` happens to
# point at (machines often keep an older Xcode selected). DEVELOPER_DIR applies to this script and its children only;
# an explicit DEVELOPER_DIR from the caller wins.
if ($IsMacOS -and -not $env:DEVELOPER_DIR) {
    $newestXcode = Get-ChildItem -Path '/Applications' -Filter 'Xcode*.app' -Directory -ErrorAction SilentlyContinue |
        ForEach-Object {
            $v = (& defaults read (Join-Path $_.FullName 'Contents/Info') CFBundleShortVersionString 2>$null)
            if ($LASTEXITCODE -eq 0 -and $v -match '^\d+(\.\d+)*$') { [pscustomobject]@{ Path = $_.FullName; Version = [version]($v + $(if ($v -notmatch '\.') { '.0' })) } }
        } |
        Sort-Object Version -Descending | Select-Object -First 1
    if ($newestXcode) {
        $env:DEVELOPER_DIR = Join-Path $newestXcode.Path 'Contents/Developer'
        Write-Host "Xcode: $($newestXcode.Version) ($($newestXcode.Path))"
    }
}

# The Android SDK: ANDROID_HOME, then ANDROID_SDK_ROOT, then the default location of each OS (as EmulatorLauncher).
function Get-AndroidSdk {
    $candidates = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT)
    if ($IsMacOS) { $candidates += Join-Path $HOME 'Library/Android/sdk' }
    elseif ($IsLinux) { $candidates += Join-Path $HOME 'Android/Sdk' }
    elseif ($env:LOCALAPPDATA) { $candidates += Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
    foreach ($c in $candidates) { if ($c -and (Test-Path $c)) { return $c } }
    return $null
}

function Get-Rid {
    $info = & dotnet --info 2>$null
    $line = $info | Where-Object { $_ -match '^\s*RID:\s*(\S+)' } | Select-Object -First 1
    if ($line -and $line -match '^\s*RID:\s*(\S+)') { return $Matches[1] }
    $os = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
    return "$os-$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant())"
}

# Must match tests/LockFob.Tests.Hosts/SourceStamp.cs: every input file, and every file under an input directory except
# files whose names start with '.' (such as .DS_Store) and directories named bin or obj (any case) or starting with
# '.'; repository-relative '/' paths sorted ordinally; one line "path:SHA256(content)" (uppercase hex) plus "\n" each;
# the stamp is the uppercase-hex SHA-256 of that UTF-8 text.
function Add-StampFiles([string]$rel, [System.Collections.Generic.List[string]]$paths) {
    $full = Join-Path $root $rel
    foreach ($f in [IO.Directory]::GetFiles($full)) {
        $name = [IO.Path]::GetFileName($f)
        if (-not $name.StartsWith('.')) { $paths.Add("$rel/$name") }
    }
    foreach ($d in [IO.Directory]::GetDirectories($full)) {
        $name = [IO.Path]::GetFileName($d)
        if ($name -eq 'bin' -or $name -eq 'obj' -or $name.StartsWith('.')) { continue }
        Add-StampFiles "$rel/$name" $paths
    }
}

function Get-SourceStamp {
    $paths = [System.Collections.Generic.List[string]]::new()
    foreach ($item in $StampInputs) {
        $rel = ($item -replace '\\', '/').TrimEnd('/')
        $full = Join-Path $root $rel
        if ([IO.File]::Exists($full)) { $paths.Add($rel) }
        elseif ([IO.Directory]::Exists($full)) { Add-StampFiles $rel $paths }
    }
    $paths.Sort([StringComparer]::Ordinal)
    $text = [Text.StringBuilder]::new()
    foreach ($p in $paths) {
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes((Join-Path $root $p))))
        [void]$text.Append($p).Append(':').Append($hash).Append("`n")
    }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text.ToString())))
}

function Invoke-HostBuild([string]$name, [hashtable]$spec, [string]$outDir, [string]$framework, [string]$variant) {
    if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
    $project = Join-Path $root $spec.Project
    $exe = if ($IsWindows) { '.exe' } else { '' }
    $outputName = if ($spec.Contains('Outputs') -and $spec.Outputs.Contains($variant)) { $spec.Outputs[$variant] } else { $spec.Output }
    $output = Join-Path $outDir ($outputName -replace '\{exe\}', $exe)
    # Wrapped in @(): an if-expression unrolls a one-element array to a string, and splatting a string passes each of
    # its characters as a separate argument.
    $extraArgs = @(if ($spec.Contains('PublishArgs') -and $spec.PublishArgs.Contains($variant)) { $spec.PublishArgs[$variant] })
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
        elseif ($spec.Kind -eq 'site') {
            # Classic ASP.NET verifies strong-name signatures (no full-trust bypass), so it cannot load the public-signed
            # assemblies of an ordinary build. The site is built fully signed with a throwaway key made for this build:
            # a different public key token than the release, which does not matter inside the test site.
            . (Join-Path $PSScriptRoot 'StrongName.ps1')
            $siteKey = Join-Path ([IO.Path]::GetTempPath()) "lockfob-site-$([guid]::NewGuid().ToString('N')).snk"
            [IO.File]::WriteAllBytes($siteKey, (New-StrongNameKeyPair).PrivateBlob)
            try {
                Write-Host "==> $name : dotnet publish (classic ASP.NET site, fully signed with a throwaway key) -> $outDir"
                & dotnet publish $project -c $Configuration -o (Join-Path $outDir 'bin') --nologo "-p:LockFobKeyFile=$siteKey" | Out-Host
            }
            finally { Remove-Item -Force $siteKey -ErrorAction SilentlyContinue }
        }
        elseif ($spec.Kind -eq 'wasm') {
            Write-Host "==> $name : dotnet publish (Blazor WebAssembly) -> $outDir"
            & dotnet publish $project -c $Configuration -o $outDir --nologo | Out-Host
        }
        elseif ($framework) {
            if ($framework -like '*-maccatalyst') {
                # One RID for this Mac (a universal build doubles the work), e.g. maccatalyst-arm64.
                $extraArgs += @('-r', ((Get-Rid) -replace '^osx-', 'maccatalyst-'))
            }
            if ($name -eq 'Maui') {
                # Only this target framework, so the build needs only this platform's workload (see the csproj).
                $extraArgs += @("-p:LockFobMauiTarget=$framework")
            }
            if ($framework -like '*-android') {
                # An emulator of this machine's architecture: one ABI instead of the four of a default Release build.
                $extraArgs += @('-r', $(if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'android-arm64' } else { 'android-x64' }))
                $sdk = Get-AndroidSdk
                if ($sdk) { $extraArgs += @("-p:AndroidSdkDirectory=$sdk") }
            }
            if ($framework -like '*-ios') {
                # A simulator build of this Mac's architecture, e.g. iossimulator-arm64. Built, not published: publishing
                # an iOS app makes a signed .ipa for devices. The .app bundle is collected from bin below.
                $rid = (Get-Rid) -replace '^osx-', 'iossimulator-'
                Write-Host "==> $name : dotnet build ($framework, $rid) -> $outDir"
                & dotnet build $project -c $Configuration -f $framework -r $rid --nologo @extraArgs | Out-Host
            }
            else {
                Write-Host "==> $name : dotnet publish ($framework) -> $outDir"
                & dotnet publish $project -c $Configuration -f $framework -o $outDir --nologo @extraArgs | Out-Host
            }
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
    if ($outputName -like '*.app' -and -not (Test-Path $output)) {
        # A Mac Catalyst publish with CreatePackage=false, and an iOS Simulator build, leave the .app bundle in the
        # project's bin folder, not in -o, named after ApplicationTitle (e.g. "LockFob MAUI host.app"); it is copied
        # under the expected name.
        $built = Get-ChildItem -Path (Join-Path (Split-Path $project) "bin/$Configuration/$framework") -Recurse -Directory `
                     -Filter '*.app' -ErrorAction SilentlyContinue |
                 Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($built) { New-Item -ItemType Directory -Force $outDir | Out-Null; Copy-Item -Recurse -Force $built.FullName $output }
    }
    if ($spec.Kind -eq 'site') {
        $config = Join-Path $outDir "bin/$($spec.Output).config"
        if (-not (Test-Path $config)) { return @{ Status = 'failed'; Path = $null; Reason = "generated site configuration not found: $config" } }
        Move-Item -Force $config (Join-Path $outDir 'Web.config')
        foreach ($f in $spec.SiteFiles) { Copy-Item (Join-Path (Split-Path $project) $f) $outDir }
        if (-not (Test-Path (Join-Path $outDir "bin/$($spec.Output)"))) {
            return @{ Status = 'failed'; Path = $null; Reason = "build output not found: $(Join-Path $outDir "bin/$($spec.Output)")" }
        }
        $output = $outDir
    }
    if ($spec.Kind -eq 'wasm' -and -not (Test-Path (Join-Path $output 'index.html'))) {
        return @{ Status = 'failed'; Path = $null; Reason = "published index.html not found in $output" }
    }
    if (-not (Test-Path $output)) { return @{ Status = 'failed'; Path = $null; Reason = "build output not found: $output" } }
    $rel = [IO.Path]::GetRelativePath($root, $output) -replace '\\', '/'
    return @{ Status = 'built'; Path = $rel; Reason = $null }
}

# Computed before building: the stamp describes the sources the builds below start from.
$stamp = Get-SourceStamp
Write-Host "Source stamp: $stamp"

# Rows of hosts not selected by -Only are kept from the previous manifest, with the stamp they were built with (a row
# from older sources then fails as stale).
$rows = [System.Collections.Generic.List[object]]::new()
if ($onlyHosts.Count -gt 0 -and (Test-Path $manifestPath)) {
    $previous = Get-Content -Raw $manifestPath | ConvertFrom-Json
    if ($previous.environment -eq $Environment) {
        foreach ($r in $previous.hosts) {
            if ($onlyHosts -notcontains $r.host) {
                $oldStamp = if ($r.PSObject.Properties['stamp']) { $r.stamp } else { $null }
                $rows.Add([ordered]@{ host = $r.host; variant = $r.variant; status = $r.status; path = $r.path; reason = $r.reason; stamp = $oldStamp })
            }
        }
    }
    else {
        Write-Warning "Previous manifest is for '$($previous.environment)', not '$Environment'; its rows are discarded."
    }
}

$buildFailed = $false
$results = @{}   # host (or host/variant for per-framework hosts) -> build result
foreach ($id in $expected) {
    $hostName, $variant = $id -split '/', 2
    if ($onlyHosts.Count -gt 0 -and $onlyHosts -notcontains $hostName) { continue }
    $hasPrerequisite = $HostBuilds.Contains($hostName) -and $HostBuilds[$hostName].Contains('Prerequisite')
    try {
        $missing = if ($hasPrerequisite) { & $HostBuilds[$hostName].Prerequisite $variant } else { $null }
    }
    catch {
        # A probe that cannot tell is never taken as "missing", so it is never allow-listed into a skip.
        $reason = "failed (probe error): $($_.Exception.Message)"
        Write-Warning "$id : $reason"
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'failed'; path = $null; reason = $reason; stamp = $stamp })
        $buildFailed = $true
        continue
    }
    if ($skips.Contains($id) -and (-not $hasPrerequisite -or $missing)) {
        Write-Host "==> $id : skipped ($($skips[$id]))"
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'skipped'; path = $null; reason = $skips[$id]; stamp = $stamp })
        continue
    }
    if ($missing) {
        Write-Warning "$id : $missing"
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'failed'; path = $null; reason = $missing; stamp = $stamp })
        $buildFailed = $true
        continue
    }
    if (-not $HostBuilds.Contains($hostName)) {
        $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = 'failed'; path = $null; reason = "no build definition for $hostName in test-hosts.ps1"; stamp = $stamp })
        $buildFailed = $true
        continue
    }
    $spec = $HostBuilds[$hostName]
    $framework = $null
    $buildKey = $hostName
    if ($spec.Contains('Frameworks')) {
        $framework = $spec.Frameworks[$variant]
        $buildKey = $id
    }
    if (-not $results.ContainsKey($buildKey)) {
        # Shared-build hosts publish once into the directory of the first variant built.
        try {
            if ($spec.Contains('Frameworks') -and -not $framework) {
                $results[$buildKey] = @{ Status = 'failed'; Path = $null; Reason = "no target framework for variant $variant in test-hosts.ps1" }
            }
            else {
                $results[$buildKey] = Invoke-HostBuild $hostName $spec (Join-Path $hostsDir "$hostName/$variant") $framework $variant
            }
        }
        catch {
            $results[$buildKey] = @{ Status = 'failed'; Path = $null; Reason = "build threw: $($_.Exception.Message)" }
        }
    }
    $res = $results[$buildKey]
    if ($res.Status -ne 'built') { $buildFailed = $true; Write-Warning "$id : $($res.Reason)" }
    $rows.Add([ordered]@{ host = $hostName; variant = $variant; status = $res.Status; path = $res.Path; reason = $res.Reason; stamp = $stamp })
}

New-Item -ItemType Directory -Force $hostsDir | Out-Null
$manifest = [ordered]@{ schema = 1; environment = $Environment; stampInputs = $StampInputs; hosts = $rows.ToArray() }
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $manifestPath -Encoding utf8NoBOM
Write-Host "Manifest: $manifestPath"
foreach ($r in $rows) { Write-Host ("  {0,-28} {1,-8} {2}" -f "$($r.host)/$($r.variant)", $r.status, ($r.reason ?? $r.path)) }

$testFailed = $false
if (-not $NoTest) {
    Write-Host "==> dotnet test --project tests/LockFob.Tests.Hosts -c $Configuration"
    # On CI (or with -KeepResults) the test results, diagnostic logs and host reports go to artifacts/hosts-results for
    # the workflow to upload or build/test-remote.ps1 -Hosts to fetch.
    $keep = $KeepResults -or $env:CI -eq 'true'
    $testArgs = if ($keep) {
        $resultsDir = Join-Path $root 'artifacts/hosts-results'
        @('--results-directory', $resultsDir, '--diagnostic', '--diagnostic-output-directory', $resultsDir)
    } else { @() }
    $savedKeep = $env:LOCKFOB_KEEP_HOST_REPORTS
    if ($keep) { $env:LOCKFOB_KEEP_HOST_REPORTS = '1' }
    try {
        & dotnet test --project (Join-Path $root 'tests/LockFob.Tests.Hosts') -c $Configuration @testArgs
        $testFailed = $LASTEXITCODE -ne 0
    }
    finally { $env:LOCKFOB_KEEP_HOST_REPORTS = $savedKeep }
}

if ($buildFailed) { Write-Host 'FAILED: one or more host builds failed.' -ForegroundColor Red }
if ($testFailed) { Write-Host 'FAILED: host tests failed.' -ForegroundColor Red }
if ($buildFailed -or $testFailed) { exit 1 }
Write-Host 'Host tests: OK' -ForegroundColor Green
exit 0
