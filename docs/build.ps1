<#
.SYNOPSIS
    Builds the LockFob documentation site with docfx and optionally serves it locally.

.DESCRIPTION
    Restores the docfx local tool pinned in dotnet-tools.json, generates the API reference from src/LockFob
    (docfx metadata), then builds the site into docs/_site (docfx build). Warnings are treated as errors, so a
    missing XML comment target, an unresolved cross-reference or a broken link fails the build.

    docfx metadata compiles src/LockFob, which is strong-named: run build/new-key.ps1 once after cloning
    (see docs/building.md).

.PARAMETER Serve
    After building, host the site at http://localhost:<Port> until Ctrl+C is pressed.

.PARAMETER Port
    The port used with -Serve. Default: 8080.

.EXAMPLE
    pwsh docs/build.ps1
.EXAMPLE
    pwsh docs/build.ps1 -Serve
#>
[CmdletBinding()]
param(
    [switch]$Serve,
    [int]$Port = 8080
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$docs = $PSScriptRoot
$root = Split-Path -Parent $docs

function Invoke-Step([string]$Description, [scriptblock]$Command) {
    Write-Host "==> $Description"
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

Push-Location $root
try {
    Invoke-Step 'Restoring local tools' { dotnet tool restore }
}
finally {
    Pop-Location
}

Push-Location $docs
try {
    Invoke-Step 'Generating API metadata' { dotnet docfx metadata docfx.json --warningsAsErrors }
    Invoke-Step 'Building the site' { dotnet docfx build docfx.json --warningsAsErrors }
    Write-Host "Site written to $(Join-Path $docs '_site')"

    if ($Serve) {
        Invoke-Step 'Serving the site' { dotnet docfx serve _site --port $Port }
    }
}
finally {
    Pop-Location
}
