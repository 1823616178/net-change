<#
.SYNOPSIS
    Builds the Windows x64 MSI installer using WiX Toolset v5.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [string]$WxsPath = 'installer/NetModeChange.wxs',
    [string]$IconPath = 'Assets/NetModeChange.ico',
    [string]$LicensePath = 'installer/License.rtf',
    [string]$ReadmePath = 'README.md'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid MSI Version '$Version'. Expected Major.Minor.Patch (e.g. 1.1.0)."
}

$resolvedPublish = (Resolve-Path $PublishDir).Path
$exePath = Join-Path $resolvedPublish 'NetModeChange.exe'
if (-not (Test-Path $exePath)) {
    throw "Published executable not found: $exePath"
}

$resolvedWxs = (Resolve-Path $WxsPath).Path
$resolvedIcon = (Resolve-Path $IconPath).Path
$resolvedLicense = (Resolve-Path $LicensePath).Path
$resolvedReadme = (Resolve-Path $ReadmePath).Path

$outDir = Split-Path -Parent $OutputPath
if (-not [string]::IsNullOrWhiteSpace($outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

$env:PATH = "$env:USERPROFILE\.dotnet\tools;$env:PATH"
if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw "WiX CLI ('wix') not found. Install via: dotnet tool install --global wix --version 5.0.2"
}

& wix build $resolvedWxs `
    -arch x64 `
    -ext WixToolset.UI.wixext `
    -culture zh-CN `
    -d "AppVersion=$cleanVersion" `
    -d "PublishDir=$resolvedPublish" `
    -d "IconPath=$resolvedIcon" `
    -d "LicensePath=$resolvedLicense" `
    -d "ReadmePath=$resolvedReadme" `
    -o $OutputPath

if ($LASTEXITCODE -ne 0) {
    throw "wix build failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path $OutputPath)) {
    throw "Expected MSI output was not created: $OutputPath"
}

$msiFile = Get-Item $OutputPath
Write-Host "Built MSI: $($msiFile.FullName) ($([Math]::Round($msiFile.Length / 1MB, 2)) MB)"
