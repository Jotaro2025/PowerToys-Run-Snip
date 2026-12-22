#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Build the Snip PowerToys Run plugin (Release) and zip the release package.

.DESCRIPTION
  Produces:
    artifacts/Snip-<version>.zip

  Archive root folder is "Snip\", matching
  %LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\.

.PARAMETER PowerToysInstallDir
  Path to a PowerToys install that provides Wox.Plugin etc. Default: C:\Program Files\PowerToys

.PARAMETER Configuration
  Build configuration. Default: Release

.PARAMETER OutputDir
  Directory for the zip and staging folder. Default: <repo>/artifacts
#>
[CmdletBinding()]
param(
    [string] $PowerToysInstallDir = "C:\Program Files\PowerToys",
    [string] $Configuration = "Release",
    [string] $OutputDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
if (-not $OutputDir) {
    $OutputDir = Join-Path $RepoRoot "artifacts"
}

$Project = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip\Community.PowerToys.Run.Plugin.Snip.csproj"
$PluginJsonPath = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip\plugin.json"
if (-not (Test-Path $Project)) {
    throw "Project not found: $Project"
}

$pluginJson = Get-Content -Raw -Path $PluginJsonPath | ConvertFrom-Json
$Version = [string]$pluginJson.Version
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "plugin.json Version is empty"
}

Write-Host "==> Building $Configuration (version $Version)"
$buildArgs = @(
    "build", $Project,
    "-c", $Configuration,
    "-p:EnableWindowsTargeting=true",
    "-p:PowerToysInstallDir=$PowerToysInstallDir",
    "-v:m"
)
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$BuildOut = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip\bin\$Configuration"
if (-not (Test-Path $BuildOut)) {
    throw "Build output not found: $BuildOut"
}

$StageRoot = Join-Path $OutputDir "staging"
$StagePlugin = Join-Path $StageRoot "Snip"
if (Test-Path $StageRoot) {
    Remove-Item -Recurse -Force $StageRoot
}
New-Item -ItemType Directory -Path $StagePlugin -Force | Out-Null

Write-Host "==> Staging plugin files from $BuildOut"
# Fail-loud whitelist (mirrors Copy-Stage in build/build-installer.ps1):
# anything unexpected in the build output stops the pack for review instead
# of silently shipping (or silently dropping) it.
$allowedDirs = @("Images", "runtimes")
$allowedFilePatterns = @("*.dll", "*.json")
Get-ChildItem -Path $BuildOut -Force | ForEach-Object {
    $name = $_.Name
    if ($name -like "*.pdb") {
        return
    }
    $allowed = $false
    if ($_.PSIsContainer) {
        $allowed = ($allowedDirs -contains $name) -or ($name -match '^[a-z]{2,3}-[A-Za-z]{2,4}$')
    }
    else {
        foreach ($pattern in $allowedFilePatterns) {
            if ($name -like $pattern) {
                $allowed = $true
                break
            }
        }
    }
    if (-not $allowed) {
        throw "Unexpected file in build output: $($_.FullName) - not on the staging whitelist in scripts/pack-release.ps1. Review it and extend the whitelist deliberately if it must ship."
    }
    Copy-Item -Path $_.FullName -Destination (Join-Path $StagePlugin $name) -Recurse -Force
}
Get-ChildItem -Path $StagePlugin -Recurse -Filter "*.pdb" -File | Remove-Item -Force
# Removed engines must not sneak back in via a stale build directory
# (HyMT translator, WeChat OCR). A stale wco_data folder already fails
# the staging whitelist above.
foreach ($stale in @("Sdcb.HyMT2Sharp.dll", "WeChatOcr.dll")) {
    if (Test-Path (Join-Path $StagePlugin $stale)) {
        throw "Self-check failed: $stale staged but its engine was removed - stale build output?"
    }
}

function Assert-Exists([string] $RelativePath) {
    $full = Join-Path $StagePlugin $RelativePath
    if (-not (Test-Path $full)) {
        throw "Self-check failed: missing $RelativePath"
    }
    Write-Host "  OK  $RelativePath"
}

Write-Host "==> Self-check"
Assert-Exists "plugin.json"
Assert-Exists "Community.PowerToys.Run.Plugin.Snip.dll"
# DynamicLoading deps manifest: without it PowerToys cannot resolve the
# plugin's NuGet dependencies from the plugin folder.
Assert-Exists "Community.PowerToys.Run.Plugin.Snip.deps.json"
$deps = Get-Content -Raw -Path (Join-Path $StagePlugin "Community.PowerToys.Run.Plugin.Snip.deps.json") | ConvertFrom-Json
if (-not $deps.libraries -or -not ($deps.libraries.PSObject.Properties.Name -match '^Microsoft\.ML\.OnnxRuntime/')) {
    throw "Self-check failed: deps.json does not list Microsoft.ML.OnnxRuntime"
}
# Native ONNX Runtime (no-RID build: under runtimes/<rid>/native/).
$nativeCandidates = @(
    "onnxruntime.dll",
    "runtimes\win-x64\native\onnxruntime.dll",
    "runtimes\win-arm64\native\onnxruntime.dll")
if (-not ($nativeCandidates | Where-Object { Test-Path (Join-Path $StagePlugin $_) })) {
    throw "Self-check failed: missing native onnxruntime.dll (looked for: $($nativeCandidates -join ', '))"
}
Write-Host "  OK  deps.json + native onnxruntime.dll"
Assert-Exists "Images\Snip.dark.png"
Assert-Exists "Images\Snip.light.png"
Assert-Exists "Microsoft.ML.OnnxRuntime.dll"
Assert-Exists "ZstdSharp.dll"
Assert-Exists "zh-CN\Community.PowerToys.Run.Plugin.Snip.resources.dll"

$stagedPluginJson = Get-Content -Raw -Path (Join-Path $StagePlugin "plugin.json") | ConvertFrom-Json
if ($stagedPluginJson.Author -eq "Microsoft Corporation" -or ($stagedPluginJson.Website -like "*aka.ms*")) {
    throw "Self-check failed: plugin.json still has Microsoft / aka.ms metadata"
}
if ($stagedPluginJson.Version -ne $Version) {
    throw "Self-check failed: staged Version mismatch"
}
Write-Host "  OK  plugin.json Author=$($stagedPluginJson.Author) Version=$($stagedPluginJson.Version)"

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Write-PluginZip([string] $ZipPath) {
    if (Test-Path $ZipPath) {
        Remove-Item -Force $ZipPath
    }
    Compress-Archive -Path $StagePlugin -DestinationPath $ZipPath -Force
    $zipSize = (Get-Item $ZipPath).Length
    Write-Host "  -> $ZipPath ($([math]::Round($zipSize/1MB, 1)) MB)"
}

$Zip = Join-Path $OutputDir "Snip-$Version.zip"

Write-Host "==> Zipping"
Write-PluginZip $Zip

Write-Host "==> Done"
Write-Host "  $Zip"
Write-Host "Unzip into: %LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\"
Write-Host "Then restart PowerToys. Folder name inside the zip is Snip\."
