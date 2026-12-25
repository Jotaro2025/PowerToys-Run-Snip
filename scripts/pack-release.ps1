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
  Path to a PowerToys install or build/PowerToysRefs that provides Wox.Plugin etc. Default: <repo>/build/PowerToysRefs

.PARAMETER Configuration
  Build configuration. Default: Release

.PARAMETER OutputDir
  Directory for the zip and staging folder. Default: <repo>/artifacts
#>
[CmdletBinding()]
param(
    [string] $PowerToysInstallDir = "",
    [string] $Configuration = "Release",
    [string] $OutputDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
if (-not $PowerToysInstallDir) {
    $PowerToysInstallDir = Join-Path $RepoRoot "build\PowerToysRefs"
}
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
    "-p:RestoreLockedMode=true",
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
    if ($name -like "*.pdb" -or $name -like "*.lib") {
        return
    }
    $allowed = $false
    if ($_.PSIsContainer) {
        # Culture pattern identical to pack-release.sh / build-installer.ps1;
        # -cmatch because -match is case-insensitive and would also accept
        # non-culture folders like "ab-cd".
        $allowed = ($allowedDirs -contains $name) -or ($name -cmatch '^[a-z]{2,3}-([A-Z][a-z]{3}|[A-Z]{2}|[0-9]{3})(-([A-Z]{2}|[0-9]{3}))?$')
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
# Link-time import libraries and non-Windows ONNX natives must not ship:
# the zip targets Windows x64+arm64 only, and runtimes/ otherwise carries
# android/ios/linux/osx natives (~300 MB) plus *.lib files.
$runtimesDir = Join-Path $StagePlugin "runtimes"
if (Test-Path $runtimesDir) {
    Get-ChildItem -Path $runtimesDir -Directory | Where-Object { $_.Name -notin @("win-x64", "win-arm64") } | Remove-Item -Recurse -Force
}
Get-ChildItem -Path $StagePlugin -Recurse -Include "*.pdb", "*.lib" -File | Remove-Item -Force
# Removed engines must not sneak back in via a stale build directory
# (HyMT translator, WeChat OCR). A stale wco_data folder already fails
# the staging whitelist above.
foreach ($stale in @("Sdcb.HyMT2Sharp.dll", "WeChatOcr.dll", "wco_data")) {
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
# Required NuGet libraries: deps.json must list each one and every managed
# runtime asset it names must actually be staged (catches a missing
# Sdcb.SimdPaddleOCR.dll / ChineseV6Tiny model assembly without guessing
# file names). Keep the list identical in pack-release.sh / build-installer.ps1.
$deps = Get-Content -Raw -Path (Join-Path $StagePlugin "Community.PowerToys.Run.Plugin.Snip.deps.json") | ConvertFrom-Json
# Microsoft.ML.OnnxRuntime 1.32+ is a native-only package: its assets live
# under runtimeTargets (portable build) or native (RID publish), while the
# managed assembly lives in Microsoft.ML.OnnxRuntime.Managed.
$ortLibKeys = @($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like "Microsoft.ML.OnnxRuntime/*" })
if ($ortLibKeys.Count -eq 0) {
    throw "Self-check failed: deps.json does not list Microsoft.ML.OnnxRuntime"
}
$ortNativeAssets = @()
foreach ($target in $deps.targets.PSObject.Properties.Value) {
    foreach ($libKey in $ortLibKeys) {
        $entry = $target.PSObject.Properties[$libKey].Value
        if ($entry -and $entry.runtimeTargets) {
            $ortNativeAssets += $entry.runtimeTargets.PSObject.Properties.Name
        }
        if ($entry -and $entry.native) {
            $ortNativeAssets += $entry.native.PSObject.Properties.Name
        }
    }
}
if (-not ($ortNativeAssets | Where-Object { $_ -like "*onnxruntime.dll" })) {
    throw "Self-check failed: deps.json lists no onnxruntime.dll native asset for Microsoft.ML.OnnxRuntime"
}
Write-Host "  OK  deps.json Microsoft.ML.OnnxRuntime (native)"
foreach ($libName in @("Microsoft.ML.OnnxRuntime.Managed", "Sdcb.SimdPaddleOCR", "Sdcb.SimdPaddleOCR.ModelProvider", "Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny", "Sdcb.SimdPaddleOCR.Models.TextLineOrientation", "Sdcb.SimdCodecs", "Sdcb.SimdCodecs.Abstractions", "Sdcb.SimdCodecs.Bmp", "Sdcb.SimdCodecs.Color.Icc", "Sdcb.SimdCodecs.Gif", "Sdcb.SimdCodecs.Heif", "Sdcb.SimdCodecs.Ico", "Sdcb.SimdCodecs.Jbig2", "Sdcb.SimdCodecs.Jpeg", "Sdcb.SimdCodecs.Jpeg.GainMap", "Sdcb.SimdCodecs.Jpeg2000", "Sdcb.SimdCodecs.Png", "Sdcb.SimdCodecs.Pnm", "Sdcb.SimdCodecs.Qoi", "Sdcb.SimdCodecs.Tiff", "Sdcb.SimdCodecs.Webp", "System.Numerics.Tensors", "ZstdSharp.Port")) {
    $libKeys = @($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like "$libName/*" })
    if ($libKeys.Count -eq 0) {
        throw "Self-check failed: deps.json does not list $libName"
    }
    $assets = @()
    $nativeAssets = @()
    foreach ($target in $deps.targets.PSObject.Properties.Value) {
        foreach ($libKey in $libKeys) {
            $entry = $target.PSObject.Properties[$libKey].Value
            if ($entry -and $entry.runtime) {
                $assets += $entry.runtime.PSObject.Properties.Name
            }
            if ($entry -and $entry.native) {
                $nativeAssets += $entry.native.PSObject.Properties.Name
            }
            if ($entry -and $entry.runtimeTargets) {
                $nativeAssets += $entry.runtimeTargets.PSObject.Properties.Name
            }
        }
    }
    # Meta packages (Microsoft.ML.OnnxRuntime) carry only native assets;
    # their managed DLL comes from the .Managed package checked separately,
    # and the Windows natives are asserted below. Link-time *.lib assets
    # are stripped during staging and never ship.
    if ($assets.Count -eq 0 -and $nativeAssets.Count -eq 0) {
        throw "Self-check failed: deps.json lists no runtime asset for $libName"
    }
    foreach ($asset in $assets) {
        $assetName = Split-Path $asset -Leaf
        if (-not (Test-Path (Join-Path $StagePlugin $assetName))) {
            throw "Self-check failed: $libName runtime asset $asset not staged"
        }
    }
    Write-Host "  OK  deps.json $libName"
}
# Native ONNX Runtime: the zip is architecture-agnostic, so a no-RID build
# must stage BOTH Windows natives under runtimes/<rid>/native/ - a single
# (host-arch) copy would silently break the other architecture.
foreach ($rid in @("win-x64", "win-arm64")) {
    Assert-Exists "runtimes\$rid\native\onnxruntime.dll"
}
Assert-Exists "Images\Snip.dark.png"
Assert-Exists "Images\Snip.light.png"
Assert-Exists "Microsoft.ML.OnnxRuntime.dll"
Assert-Exists "Sdcb.SimdPaddleOCR.dll"
Assert-Exists "Sdcb.SimdCodecs.dll"
Assert-Exists "Sdcb.SimdCodecs.Heif.dll"
Assert-Exists "Sdcb.SimdCodecs.Webp.dll"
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
