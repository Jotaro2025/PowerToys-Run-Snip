#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Build, deploy the Snip plugin to the local PowerToys Run folder, and safely restart PowerToys.

.DESCRIPTION
  1. Builds Community.PowerToys.Run.Plugin.Snip (Release by default).
  2. Stops running PowerToys processes so locked plugin DLLs can be replaced.
  3. Mirrors build output (excluding *.pdb) into:
       %LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip
  4. Verifies whether the current process is attached to the interactive desktop
     ("Default" with an active Shell_TrayWnd) before starting PowerToys:
       - On an interactive desktop: starts PowerToys and waits for both PowerToys
         and PowerToys.PowerLauncher processes to come up.
       - On an isolated/non-interactive desktop (e.g. sandboxed agent shells):
         skips launching PowerToys so no headless/unreachable instance is left behind.

.PARAMETER PowerToysInstallDir
  Path to PowerToys install (for launching PowerToys.exe). Default: C:\Program Files\PowerToys

.PARAMETER PowerToysRefsDir
  Path to compile-time PowerToys reference assemblies. Default: <repo>/build/PowerToysRefs

.PARAMETER Configuration
  Build configuration. Default: Release

.PARAMETER PluginDir
  Target Snip plugin directory. Default: %LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip

.PARAMETER SkipBuild
  Skip dotnet build and deploy existing bin\<Configuration> output.

.PARAMETER SkipStop
  Do not stop running PowerToys processes before copying files (useful when deploying to an alternate -PluginDir).

.PARAMETER NoStart
  Deploy files after stopping PowerToys, without starting PowerToys afterwards.

.PARAMETER StartTimeoutSeconds
  Seconds to wait for PowerToys and PowerToys.PowerLauncher after launch. Default: 15
#>
[CmdletBinding()]
param(
    [string] $PowerToysInstallDir = "C:\Program Files\PowerToys",
    [string] $PowerToysRefsDir = "",
    [string] $Configuration = "Release",
    [string] $PluginDir = "",
    [switch] $SkipBuild,
    [switch] $SkipStop,
    [switch] $NoStart,
    [int] $StartTimeoutSeconds = 15
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if (-not $PowerToysRefsDir) {
    $PowerToysRefsDir = Join-Path $RepoRoot "build\PowerToysRefs"
}
$Project = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip\Community.PowerToys.Run.Plugin.Snip.csproj"
$PowerToysExe = Join-Path $PowerToysInstallDir "PowerToys.exe"

if (-not $PluginDir) {
    $PluginDir = Join-Path $env:LOCALAPPDATA "Microsoft\PowerToys\PowerToys Run\Plugins\Snip"
}

function Get-DesktopContext {
    if (-not ("SnipDeployDesktopProbe" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class SnipDeployDesktopProbe
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(
        IntPtr hObj,
        int nIndex,
        byte[] pvInfo,
        int nLength,
        out int lpnLengthNeeded);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    private static string ReadObjectName(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[512];
        int needed;
        if (GetUserObjectInformation(handle, 2, buffer, buffer.Length, out needed))
        {
            return Encoding.Unicode.GetString(buffer, 0, Math.Max(0, needed - 2));
        }

        return string.Empty;
    }

    public static string GetWindowStationName() => ReadObjectName(GetProcessWindowStation());

    public static string GetDesktopName() => ReadObjectName(GetThreadDesktop(GetCurrentThreadId()));

    public static long GetTrayWindowHandle() => FindWindow("Shell_TrayWnd", null).ToInt64();
}
"@
    }

    $winSta = [SnipDeployDesktopProbe]::GetWindowStationName()
    $desktop = [SnipDeployDesktopProbe]::GetDesktopName()
    $trayHwnd = [SnipDeployDesktopProbe]::GetTrayWindowHandle()
    $isInteractive = ($winSta -eq "WinSta0") -and ($desktop -eq "Default") -and ($trayHwnd -ne 0)

    return [pscustomobject]@{
        WindowStation = $winSta
        Desktop       = $desktop
        TrayHwnd      = $trayHwnd
        IsInteractive = $isInteractive
    }
}

if (-not $SkipBuild) {
    if (-not (Test-Path $Project)) {
        throw "Project not found: $Project"
    }

    Write-Host "==> Building $Configuration"
    & dotnet build $Project `
        -c $Configuration `
        -p:EnableWindowsTargeting=true `
        "-p:PowerToysInstallDir=$PowerToysRefsDir" `
        -v:m
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }
}

$BuildOut = Join-Path $RepoRoot "Community.PowerToys.Run.Plugin.Snip\bin\$Configuration"
$BuiltDll = Join-Path $BuildOut "Community.PowerToys.Run.Plugin.Snip.dll"
if (-not (Test-Path $BuiltDll)) {
    throw "Build output missing: $BuiltDll"
}
# Fail before stopping PowerToys if the build output is incomplete (same
# key assemblies the pack scripts self-check).
foreach ($required in @(
        "plugin.json",
        "Community.PowerToys.Run.Plugin.Snip.deps.json",
        "Sdcb.SimdPaddleOCR.dll",
        "Sdcb.SimdCodecs.dll",
        "Sdcb.SimdCodecs.Abstractions.dll",
        "Sdcb.SimdCodecs.Bmp.dll",
        "Sdcb.SimdCodecs.Color.Icc.dll",
        "Sdcb.SimdCodecs.Gif.dll",
        "Sdcb.SimdCodecs.Heif.dll",
        "Sdcb.SimdCodecs.Ico.dll",
        "Sdcb.SimdCodecs.Jbig2.dll",
        "Sdcb.SimdCodecs.Jpeg.dll",
        "Sdcb.SimdCodecs.Jpeg.GainMap.dll",
        "Sdcb.SimdCodecs.Jpeg2000.dll",
        "Sdcb.SimdCodecs.Png.dll",
        "Sdcb.SimdCodecs.Pnm.dll",
        "Sdcb.SimdCodecs.Qoi.dll",
        "Sdcb.SimdCodecs.Tiff.dll",
        "Sdcb.SimdCodecs.Webp.dll",
        "Microsoft.ML.OnnxRuntime.dll",
        "ZstdSharp.dll")) {
    if (-not (Test-Path (Join-Path $BuildOut $required))) {
        throw "Build output missing $required (incomplete build?); not deploying"
    }
}

if ($SkipStop) {
    Write-Host "==> Skipping PowerToys stop (-SkipStop)"
}
else {
    Write-Host "==> Stopping running PowerToys processes"
    $running = @(Get-Process -Name "PowerToys*" -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        $running | Stop-Process -Force
        $stopDeadline = (Get-Date).AddSeconds(10)
        while ((Get-Process -Name "PowerToys*" -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $stopDeadline)) {
            Start-Sleep -Milliseconds 200
        }

        $leftover = @(Get-Process -Name "PowerToys*" -ErrorAction SilentlyContinue)
        if ($leftover.Count -gt 0) {
            $names = ($leftover | ForEach-Object { "$($_.Name)($($_.Id))" }) -join ", "
            throw "Timed out waiting for PowerToys processes to exit: $names"
        }
    }
}

Write-Host "==> Syncing plugin files to $PluginDir"
New-Item -ItemType Directory -Path $PluginDir -Force | Out-Null

$robocopyArgs = @(
    $BuildOut,
    $PluginDir,
    "/E",
    "/PURGE",
    "/XF", "*.pdb", "*.lib",
    "/XD", "android", "ios", "linux-x64", "linux-arm64", "osx-arm64",
    "/NFL", "/NDL", "/NJH", "/NJS", "/NC", "/NS"
)
& robocopy @robocopyArgs
$rc = $LASTEXITCODE
$global:LASTEXITCODE = 0
if ($rc -ge 8) {
    throw "robocopy failed with exit code $rc"
}

$deployedDll = Get-Item (Join-Path $PluginDir "Community.PowerToys.Run.Plugin.Snip.dll")
Write-Host ("  OK  Deployed {0} ({1:yyyy-MM-dd HH:mm:ss})" -f $deployedDll.Name, $deployedDll.LastWriteTime)

if ($NoStart) {
    Write-Host "==> Skipping PowerToys launch (-NoStart)"
    return
}

if (-not (Test-Path $PowerToysExe)) {
    Write-Warning "PowerToys.exe not found at '$PowerToysExe'. Files were deployed, please start PowerToys manually."
    return
}

$desk = Get-DesktopContext
if (-not $desk.IsInteractive) {
    $msg = (
        "Current session is not an interactive user desktop (WinSta='{0}', Desktop='{1}', Shell_TrayWnd={2}). " +
        "Skipped starting PowerToys so a headless/unreachable instance is not left running. " +
        "Please start PowerToys manually from your desktop."
    ) -f $desk.WindowStation, $desk.Desktop, $desk.TrayHwnd
    Write-Warning $msg
    return
}

Write-Host "==> Starting PowerToys on interactive desktop ($($desk.WindowStation)\$($desk.Desktop))"
Start-Process -FilePath $PowerToysExe | Out-Null

$startDeadline = (Get-Date).AddSeconds([Math]::Max(3, $StartTimeoutSeconds))
$runnerOk = $false
$launcherOk = $false

while ((Get-Date) -lt $startDeadline) {
    $pt = Get-Process -Name "PowerToys" -ErrorAction SilentlyContinue | Select-Object -First 1
    $pl = Get-Process -Name "PowerToys.PowerLauncher" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pt -and $pl) {
        $runnerOk = $true
        $launcherOk = $true
        break
    }

    Start-Sleep -Milliseconds 300
}

if (-not ($runnerOk -and $launcherOk)) {
    throw "PowerToys did not finish starting within $StartTimeoutSeconds seconds (PowerToys=$runnerOk, PowerLauncher=$launcherOk)."
}

# Brief stability check to ensure processes do not immediately exit after launch.
Start-Sleep -Seconds 1
$ptFinal = Get-Process -Name "PowerToys" -ErrorAction SilentlyContinue | Select-Object -First 1
$plFinal = Get-Process -Name "PowerToys.PowerLauncher" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not ($ptFinal -and $plFinal)) {
    throw "PowerToys exited unexpectedly shortly after launch."
}

Write-Host "==> PowerToys started (PowerToys PID=$($ptFinal.Id), PowerLauncher PID=$($plFinal.Id))"
