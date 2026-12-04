#Requires -Version 7
<#
.SYNOPSIS
  Builds the LockFob documentation site and packs it into a zip file for uploading to the web site.

.DESCRIPTION
  1. Deletes docs/_site and docs/api, so that no page of an earlier build (for example of a type that no longer
     exists) gets into the archive.
  2. Builds the site with docs/build.ps1 (docfx metadata, then docfx build, warnings as errors).
  3. Packs the contents of docs/_site, with the site's files at the root of the archive, into
     artifacts/site/lockfob_site.zip (or -Output). Entry names use '/', as web servers and unzip on Linux expect.

  The archive is what gets uploaded; this script uploads nothing.

.PARAMETER Output
  The zip file to create. Default: artifacts/site/lockfob_site.zip. An existing file is replaced.

.EXAMPLE
  pwsh build/build-site.ps1
#>
[CmdletBinding()]
param([string]$Output)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$docs = Join-Path $root 'docs'
$site = Join-Path $docs '_site'
if (-not $Output) { $Output = Join-Path $root 'artifacts/site/lockfob_site.zip' }
$Output = [System.IO.Path]::GetFullPath($Output)

foreach ($generated in $site, (Join-Path $docs 'api')) {
    if (Test-Path $generated) { Remove-Item -Recurse -Force $generated }
}

& pwsh -NoProfile -File (Join-Path $docs 'build.ps1')
if ($LASTEXITCODE -ne 0) { throw "docs/build.ps1 failed with exit code $LASTEXITCODE." }
if (-not (Test-Path (Join-Path $site 'index.html'))) { throw "The build produced no $site/index.html." }

New-Item -ItemType Directory -Force (Split-Path $Output) | Out-Null
if (Test-Path $Output) { Remove-Item -Force $Output }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($site, $Output, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$zip = [System.IO.Compression.ZipFile]::OpenRead($Output)
try {
    $count = $zip.Entries.Count
    if (-not ($zip.Entries | Where-Object FullName -eq 'index.html')) { throw "index.html is not at the root of $Output." }
    if ($zip.Entries | Where-Object { $_.FullName.Contains('\') }) { throw "$Output has entry names with '\'." }
} finally { $zip.Dispose() }
Write-Host ("Site archive: {0} ({1} files, {2:N0} KB)" -f $Output, $count, ((Get-Item $Output).Length / 1KB))
