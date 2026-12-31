<#
.SYNOPSIS
    Updates <Version> in NetModeChange.csproj and assemblyIdentity version in app.manifest.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$AssemblyVersion,

    [string]$ProjectPath = 'NetModeChange.csproj',
    [string]$ManifestPath = 'app.manifest'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid Version '$Version'. Expected Major.Minor.Patch."
}
if ($AssemblyVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Invalid AssemblyVersion '$AssemblyVersion'. Expected Major.Minor.Patch.Revision."
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# Update NetModeChange.csproj
$csprojFullPath = (Resolve-Path $ProjectPath).Path
$csprojContent = [System.IO.File]::ReadAllText($csprojFullPath, $utf8NoBom)
$updatedCsproj = [regex]::Replace(
    $csprojContent,
    '<Version>[^<]+</Version>',
    "<Version>$Version</Version>",
    1)
if ($updatedCsproj -eq $csprojContent -and $csprojContent -notmatch "<Version>$([regex]::Escape($Version))</Version>") {
    throw "Could not find <Version> element in $ProjectPath."
}
if ($updatedCsproj -ne $csprojContent) {
    [System.IO.File]::WriteAllText($csprojFullPath, $updatedCsproj, $utf8NoBom)
}

# Update app.manifest
$manifestFullPath = (Resolve-Path $ManifestPath).Path
$manifestContent = [System.IO.File]::ReadAllText($manifestFullPath, $utf8NoBom)
$updatedManifest = [regex]::Replace(
    $manifestContent,
    '(<assemblyIdentity\s+version=")[^"]+(")',
    "`${1}$AssemblyVersion`$2",
    1)
if ($updatedManifest -eq $manifestContent -and $manifestContent -notmatch "version=""$([regex]::Escape($AssemblyVersion))""") {
    throw "Could not find assemblyIdentity version attribute in $ManifestPath."
}
if ($updatedManifest -ne $manifestContent) {
    [System.IO.File]::WriteAllText($manifestFullPath, $updatedManifest, $utf8NoBom)
}

Write-Host "Synced version files -> Version=$Version, AssemblyVersion=$AssemblyVersion"
