#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Build the Snip plugin for x64 and ARM64 and compile the Inno Setup installers.

.DESCRIPTION
  For each architecture (win-x64, win-arm64):
    1. dotnet build -c Release -p:RuntimeIdentifier=<rid> into artifacts/installer/build/<arch>
    2. stage artifacts/installer/stage/<arch>/Snip  (no *.pdb)
    3. ISCC installer/Snip.iss

  Output (artifacts/installer):
    Snip-Setup-<version>-x64.exe
    Snip-Setup-<version>-arm64.exe

  The version is read from Community.PowerToys.Run.Plugin.Snip/plugin.json (the csproj has no
  <Version>) and passed to ISCC as /DAppVersion.

  On Linux/macOS the script runs ISCC.exe through wine (set -IsccPath to the Windows path of ISCC,
  for example "C:\InnoSetup6\ISCC.exe" inside your WINEPREFIX).

.PARAMETER PowerToysInstallDir
  PowerToys install (or build/PowerToysRefs) providing Wox.Plugin etc. Default: <repo>/build/PowerToysRefs

.PARAMETER IsccPath
  Path to ISCC.exe. Default: auto-detect (PATH, Inno Setup 6 under Program Files / LocalAppData).

.PARAMETER Architectures
  Subset of x64, arm64. Default: both.

.PARAMETER OutputDir
  Default: <repo>/artifacts/installer

.PARAMETER SkipBuild
  Reuse artifacts/installer/build/<arch> from a previous run.
#>
[CmdletBinding()]
param(
    [string] $PowerToysInstallDir = "",
    [string] $IsccPath = "",
    [ValidateSet("x64", "arm64")]
    [string[]] $Architectures = @("x64", "arm64"),
    [string] $Configuration = "Release",
    [string] $OutputDir = "",
    [switch] $SkipBuild
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if (-not $PowerToysInstallDir) {
    $PowerToysInstallDir = Join-Path $RepoRoot "build\PowerToysRefs"
}
if (-not $OutputDir) {
    $OutputDir = Join-Path $RepoRoot "artifacts/installer"
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path

$Project = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip/Community.PowerToys.Run.Plugin.Snip.csproj"
$PluginJsonPath = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip/plugin.json"
$IssPath = Join-Path $RepoRoot "installer/Snip.iss"
$RunningOnWindows = ($PSVersionTable.PSEdition -eq "Desktop") -or $IsWindows

$Version = [string](Get-Content -Raw -Path $PluginJsonPath | ConvertFrom-Json).Version
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
    throw "plugin.json Version '$Version' is not a numeric x.y.z version"
}
Write-Host "==> Snip $Version — architectures: $($Architectures -join ', ')"

function Find-Iscc {
    if ($IsccPath) {
        if ($RunningOnWindows -and -not (Test-Path $IsccPath)) {
            throw "ISCC not found: $IsccPath"
        }
        return $IsccPath
    }
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }
    $candidates = @()
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, (Join-Path ([string]$env:LOCALAPPDATA) "Programs"))) {
        if ($base) {
            $candidates += Join-Path $base "Inno Setup 6\ISCC.exe"
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path $c) {
            return $c
        }
    }
    throw "ISCC.exe (Inno Setup 6.5+) not found. Install it (choco install innosetup / winget install JRSoftware.InnoSetup) or pass -IsccPath."
}

function ConvertTo-IsccPath([string] $Path) {
    if ($RunningOnWindows) {
        return $Path.Replace('/', '\')
    }
    $w = & winepath -w $Path
    if ($LASTEXITCODE -ne 0) {
        throw "winepath failed for $Path"
    }
    return ($w | Select-Object -Last 1).Trim()
}

function Invoke-Iscc([string[]] $IsccArgs) {
    if ($RunningOnWindows) {
        & $script:Iscc @IsccArgs
    }
    else {
        & wine $script:Iscc @IsccArgs
    }
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
}

function Assert-Exists([string] $Root, [string] $RelativePath) {
    if (-not (Test-Path (Join-Path $Root $RelativePath))) {
        throw "Self-check failed: $Root is missing $RelativePath"
    }
}

function Copy-Stage([string] $From, [string] $To, [string] $Arch) {
    if (Test-Path $To) {
        Remove-Item -Recurse -Force $To
    }
    New-Item -ItemType Directory -Path $To -Force | Out-Null

    # Whitelist staging (was: copy the whole publish directory). Anything in
    # the publish output that is not listed here fails the build loudly
    # instead of being silently shipped (stale/foreign files) or silently
    # dropped (a new dependency content file) — review the file, then extend
    # the whitelist deliberately. Satellite-assembly culture folders
    # (zh-CN, ...) are matched by pattern.
    $allowedDirs = @("Images", "runtimes")
    $allowedFilePatterns = @("*.dll", "*.json")
    Get-ChildItem -Path $From -Force | ForEach-Object {
        if ($_.Name -like "*.pdb" -or $_.Name -like "*.lib") {
            # Link-time import libraries (onnxruntime*.lib from the RID
            # publish) never ship in the installer.
            return
        }
        $allowed = $false
        if ($_.PSIsContainer) {
            # Culture pattern identical to scripts/pack-release.sh/.ps1;
            # -cmatch because -match is case-insensitive.
            $allowed = ($allowedDirs -contains $_.Name) -or ($_.Name -cmatch '^[a-z]{2,3}-([A-Z][a-z]{3}|[A-Z]{2}|[0-9]{3})(-([A-Z]{2}|[0-9]{3}))?$')
        }
        else {
            foreach ($pattern in $allowedFilePatterns) {
                if ($_.Name -like $pattern) {
                    $allowed = $true
                    break
                }
            }
        }
        if (-not $allowed) {
            throw "Unexpected file in publish output: $($_.FullName) — not on the staging whitelist in Copy-Stage (build/build-installer.ps1). Review it and extend the whitelist deliberately if it must ship."
        }
        Copy-Item -Path $_.FullName -Destination (Join-Path $To $_.Name) -Recurse -Force
    }
    $runtimesDir = Join-Path $To "runtimes"
    if (Test-Path $runtimesDir) {
        Get-ChildItem -Path $runtimesDir -Directory | Where-Object { $_.Name -notin @("win-x64", "win-arm64") } | Remove-Item -Recurse -Force
    }
    Get-ChildItem -Path $To -Recurse -Include "*.pdb", "*.lib" -File | Remove-Item -Force

    foreach ($rel in @(
            "plugin.json",
            "Community.PowerToys.Run.Plugin.Snip.dll",
            # DynamicLoading deps manifest: without it PowerToys cannot
            # resolve the plugin's NuGet dependencies from the plugin folder.
            "Community.PowerToys.Run.Plugin.Snip.deps.json",
            "Images/Snip.dark.png",
            "Images/Snip.light.png",
            "Microsoft.ML.OnnxRuntime.dll",
            "Sdcb.SimdPaddleOCR.dll",
            "Sdcb.SimdCodecs.dll",
            "Sdcb.SimdCodecs.Heif.dll",
            "Sdcb.SimdCodecs.Webp.dll",
            "ZstdSharp.dll",
            "zh-CN/Community.PowerToys.Run.Plugin.Snip.resources.dll")) {
        Assert-Exists $To $rel
    }

    # Native ONNX Runtime: RID publish flattens it to the stage root, but
    # accept the runtimes/<rid>/native layout too so a publish-mode change
    # is caught here rather than at first translation on a user machine.
    $nativeCandidates = @(
        "onnxruntime.dll",
        "runtimes/win-$Arch/native/onnxruntime.dll")
    if (-not ($nativeCandidates | Where-Object { Test-Path (Join-Path $To $_) })) {
        throw "Self-check failed: $To is missing native onnxruntime.dll (looked for: $($nativeCandidates -join ', '))"
    }
    # A RID publish must not carry the other architecture's native: it
    # would mean the publish was not actually RID-scoped.
    $otherArch = if ($Arch -eq "x64") { "arm64" } else { "x64" }
    if (Test-Path (Join-Path $To "runtimes/win-$otherArch/native/onnxruntime.dll")) {
        throw "Self-check failed: $To contains win-$otherArch native onnxruntime.dll in a win-$Arch installer"
    }

    # Required NuGet libraries: deps.json must list each one and every
    # managed runtime asset it names must actually be staged (catches a
    # missing Sdcb.SimdPaddleOCR.dll / ChineseV6Tiny model assembly without
    # guessing file names). Keep the list identical in
    # scripts/pack-release.sh/.ps1.
    $deps = Get-Content -Raw -Path (Join-Path $To "Community.PowerToys.Run.Plugin.Snip.deps.json") | ConvertFrom-Json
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
        # Meta packages (Microsoft.ML.OnnxRuntime) carry only native
        # assets; their managed DLL comes from the .Managed package
        # checked separately, and the native onnxruntime.dll is asserted
        # above. Link-time *.lib assets are stripped and never ship.
        if ($assets.Count -eq 0 -and $nativeAssets.Count -eq 0) {
            throw "Self-check failed: deps.json lists no runtime asset for $libName"
        }
        foreach ($asset in $assets) {
            $assetName = Split-Path $asset -Leaf
            if (-not (Test-Path (Join-Path $To $assetName))) {
                throw "Self-check failed: $libName runtime asset $asset not staged in $To"
            }
        }
    }

    # Removed engines must not sneak back in via a stale build directory
    # (-SkipBuild reuse): HyMT / Tencent translators and WeChat OCR are gone.
    # (A stale wco_data folder already fails the staging whitelist above.)
    foreach ($stale in @("Sdcb.HyMT2Sharp.dll", "WeChatOcr.dll", "wco_data")) {
        if (Test-Path (Join-Path $To $stale)) {
            throw "Self-check failed: $To still contains removed dependency $stale (stale build output?)"
        }
    }
    $staged = Get-Content -Raw -Path (Join-Path $To "plugin.json") | ConvertFrom-Json
    if ($staged.Version -ne $Version) {
        throw "Self-check failed: staged plugin.json Version $($staged.Version) != $Version"
    }
    $bytes = (Get-ChildItem -Path $To -Recurse -File | Measure-Object -Sum Length).Sum
    Write-Host ("  staged {0} ({1:N1} MB)" -f $To, ($bytes / 1MB))
}

$script:Iscc = Find-Iscc
Write-Host "==> ISCC: $script:Iscc"

$BuildRoot = Join-Path $OutputDir "build"
$StageRoot = Join-Path $OutputDir "stage"
$results = @()

foreach ($arch in $Architectures) {
    $rid = "win-$arch"
    $buildOut = Join-Path $BuildRoot $arch
    if (-not $SkipBuild) {
        Write-Host "==> dotnet publish ($rid, $Configuration, R2R)"
        if (Test-Path $buildOut) {
            Remove-Item -Recurse -Force $buildOut
        }
        $buildArgs = @(
            "publish", $Project,
            "-c", $Configuration,
            "-p:RuntimeIdentifier=$rid",
            # The checked-in PowerToys host references are x64. Compile managed
            # IL as AnyCPU; the RID still selects ARM64/x64 assets and R2R code.
            "-p:PlatformTarget=AnyCPU",
            "-p:SelfContained=false",
            "-p:RestoreLockedMode=true",
            "-p:EnableWindowsTargeting=true",
            "-p:PowerToysInstallDir=$PowerToysInstallDir",
            # ReadyToRun: precompiled native code trims JIT time when PowerToys
            # loads the plugin. Framework-dependent, so only the plugin's own
            # assemblies grow (~20-30%... measured ~2x on this assembly);
            # accepts any runtime >= the build's. publish (not build) is
            # required — the Crossgen step only runs on publish.
            "-p:PublishReadyToRun=true",
            "-o", $buildOut,
            "-v:m"
        )
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish ($rid) failed with exit code $LASTEXITCODE"
        }
    }
    if (-not (Test-Path (Join-Path $buildOut "Community.PowerToys.Run.Plugin.Snip.dll"))) {
        throw "Build output not found: $buildOut"
    }

    $stage = Join-Path $StageRoot "$arch/Snip"
    Write-Host "==> Stage $arch"
    Copy-Stage $buildOut $stage $arch

    Write-Host "==> ISCC $arch"
    Invoke-Iscc @(
        "/Q",
        "/DAppVersion=$Version",
        "/DArch=$arch",
        "/DStageDir=$(ConvertTo-IsccPath $stage)",
        "/DOutputDir=$(ConvertTo-IsccPath $OutputDir)",
        (ConvertTo-IsccPath $IssPath)
    )
    $exe = Join-Path $OutputDir "Snip-Setup-$Version-$arch.exe"
    if (-not (Test-Path $exe)) {
        throw "Expected installer not produced: $exe"
    }
    $size = (Get-Item $exe).Length
    Write-Host ("  -> {0} ({1:N1} MB)" -f $exe, ($size / 1MB))
    $results += $exe
}

Write-Host "==> Done ($($results.Count) installers)"
$results | ForEach-Object { Write-Host "  $_" }
