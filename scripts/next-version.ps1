<#
.SYNOPSIS
    Computes the next semantic version for NetModeChange.
    Rule: Every 10 minor versions (0..9) increments the major version and resets minor to 0.
    Sequence: 1.0.0 -> 1.1.0 -> ... -> 1.9.0 -> 2.0.0 -> 2.1.0 -> ... -> 2.9.0 -> 3.0.0
#>
param(
    [string]$OverrideVersion = '',
    [string[]]$Tags = $null,
    [int]$MinorPerMajor = 10,
    [string]$GitHubOutputPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($MinorPerMajor -lt 1) {
    throw "MinorPerMajor must be >= 1 (got $MinorPerMajor)."
}

# Collect existing tags from git if not explicitly passed (facilitates unit testing)
if ($null -eq $Tags) {
    $gitTags = @(git tag --list 'v*' 2>$null | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
} else {
    $gitTags = @($Tags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

$parsedTags = foreach ($t in $gitTags) {
    $trimmed = $t.Trim()
    if ($trimmed -match '^v(\d+)\.(\d+)(?:\.(\d+))?$') {
        [pscustomobject]@{
            Tag   = $trimmed
            Major = [int]$Matches[1]
            Minor = [int]$Matches[2]
            Patch = if ($Matches[3]) { [int]$Matches[3] } else { 0 }
        }
    }
}

$latest = $parsedTags |
    Sort-Object -Property Major, Minor, Patch -Descending |
    Select-Object -First 1

$previousTag = if ($latest) { $latest.Tag } else { '' }

if (-not [string]::IsNullOrWhiteSpace($OverrideVersion)) {
    $clean = $OverrideVersion.Trim().TrimStart('v', 'V')
    if ($clean -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
        throw "Invalid OverrideVersion '$OverrideVersion'. Expected format: Major.Minor.Patch (e.g. 1.2.0)."
    }
    $nextMajor = [int]$Matches[1]
    $nextMinor = [int]$Matches[2]
    $nextPatch = [int]$Matches[3]
}
elseif ($null -eq $latest) {
    $nextMajor = 1
    $nextMinor = 0
    $nextPatch = 0
}
else {
    $nextMajor = $latest.Major
    $nextMinor = $latest.Minor + 1
    $nextPatch = 0
    if ($nextMinor -ge $MinorPerMajor) {
        $nextMajor += [int][Math]::Floor($nextMinor / $MinorPerMajor)
        $nextMinor = $nextMinor % $MinorPerMajor
    }
}

$nextVersion = "$nextMajor.$nextMinor.$nextPatch"
$nextTag = "v$nextVersion"
$assemblyVersion = "$nextMajor.$nextMinor.$nextPatch.0"

$result = [pscustomobject]@{
    version          = $nextVersion
    tag              = $nextTag
    assembly_version = $assemblyVersion
    previous_tag     = $previousTag
}

if (-not [string]::IsNullOrWhiteSpace($GitHubOutputPath)) {
    @(
        "version=$nextVersion"
        "tag=$nextTag"
        "assembly_version=$assemblyVersion"
        "previous_tag=$previousTag"
    ) | Out-File -FilePath $GitHubOutputPath -Encoding utf8 -Append
}

$result | ConvertTo-Json -Compress
