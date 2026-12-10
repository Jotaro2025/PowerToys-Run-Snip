# Snip — PowerToys Run Screenshot & Offline Translation Plugin

**[中文](README.md) | [English](README.en.md)**

A **screenshot & offline translation** plugin for PowerToys Run (the PowerToys launcher): region / active-window / full-screen capture, annotations, scroll capture, GIF recording, OCR text extraction, QR/barcode scanning, image translation, text translation, pin-to-screen, and a local translation API for browser extensions. Pure C#/WPF. Does **not** modify PowerToys and does **not** depend on the TDS binary.

Plugin metadata / version: [`plugin.json`](Community.PowerToys.Run.Plugin.Snip/plugin.json) (Author: Jotaro2025).

## Acknowledgments & Sources

This plugin targets / depends on the official host and references the following projects’ ideas or packages. **Not affiliated with Microsoft** — community plugin.

| Project | Role | License / notes |
|---------|------|-----------------|
| **[microsoft/PowerToys](https://github.com/microsoft/PowerToys)** | PowerToys Run plugin host; references shipped assemblies such as `Wox.Plugin` | MIT |
| **[LdotJdot/TDS](https://github.com/LdotJdot/TDS)** ([`TDSAot/ScreenShot/`](https://github.com/LdotJdot/TDS/tree/main/TDSAot/ScreenShot)) | Region screenshot capture, overlay, annotation, and **scroll-capture stitching** ideas; this repo is a pure C#/WPF reimplementation for PowerToys Run | Does **not** depend on the TDS binary; does **not** modify PowerToys |
| **[Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR)** ([NuGet](https://www.nuget.org/packages/Sdcb.SimdPaddleOCR)) | Built-in offline OCR (pure C# PP-OCRv6 inference with embedded ChineseV6Tiny models, zero native dependencies) | Apache-2.0 |
| **[WeChatOcr](https://github.com/ZGGSONG/WeChatOcr)** ([NuGet](https://www.nuget.org/packages/WeChatOcr/)) | Optional OCR for text extraction / image translation | Package reference only; package states “Study only, do not use for commercial purposes”; OCR binaries from the WeChat ecosystem |
| **Mozilla Firefox Translations / Bergamot** (via [ONNX Runtime](https://github.com/microsoft/onnxruntime) & [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp)) | Default in-process offline neural machine translation (Firefox NMT); language packs download on demand from Mozilla Remote Settings with SHA-256 verification | Models download on demand and are **not bundled** |
| New code in this repo | Plugin itself | [MIT](LICENSE) |

> **Study-only note:** WeChatOcr is documented for learning / research. Evaluate compliance and alternatives before commercial use (or use the built-in PaddleOCR / Windows OCR engines).

## Features

In PowerToys Run, type the keyword `snip` for (icons adapt automatically to light/dark theme):

- **Region screenshot**: overlay selection + annotate / scroll capture / GIF recording / OCR / image translate / pin
- **Active window**: capture the current active window directly
- **Full screen**: capture the active monitor directly
- **Text translation**: open the standalone text translator window, or type `snip t <text>`, `snip tr <text>`, `snip translate <text>`, or `snip 翻译 <text>` inline in Run
- **Settings**: opens the Fluent-styled dedicated Snip settings window (also available via the context menu gear action or `Ctrl+Shift+S` on any `snip` result)

You can also configure a **global hotkey** in settings to start a region capture directly; delayed captures show a visible countdown overlay.

### Region editor

- Drag to select, eight-handle resize, magnifier HUD, and live size tip
- **9 annotation tools**: rectangle, ellipse, arrow, line, pen, translucent highlight, numbered step, text, mosaic (cycles pixelate / Gaussian blur / solid fill on click)
- 7-color palette + 4 stroke widths (remembers last used color and width); undo / redo
- Export formats: **PNG (default) / JPEG / BMP**
- Shortcuts: Enter finish, Esc cancel, right-click cancel, Ctrl+C copy, Ctrl+S save, Ctrl+Z undo, Ctrl+Y redo, Delete remove selected annotation
- **Scroll capture** (UX from TDS): after selecting a region, click **Scroll capture** — hole-punches the overlay, auto-scrolls with live preview, and stitches once on Done/Save. Wheel prefers `SendInput(MOUSEEVENTF_WHEEL)` (works with Chromium/Edge), then falls back to UIA / `WM_MOUSEWHEEL`; overlay is session-hidden once to reduce flicker; mid-stop via floating **Stop** strip / Esc / Space keeps frames already captured. Retained raw tiles have a 256 MiB budget; capture stops with a save hint at the memory or stitched-height limit
- **GIF recording**: built-in zero-dependency GIF89a encoder; scales the selection proportionally to a max dimension of 960 px, targets an 80 ms sampling interval, and records actual capture timing for playback. Use the floating **Stop** strip / Esc / Space to save. Capture saves automatically at 300 frames or its 24–256 MiB retained-frame budget. A pending save blocks another recording; closing the snip window cancels capture and encoding
- **Text extraction (OCR) & barcode scanning**: runs OCR in parallel with zero-dependency QR code (including recursive multi-QR) and Code-128B barcode scanning; editable result window with copy (`Ctrl+C`) and Markdown table / JSON export (`Ctrl+E`); closing returns to the overlay
- **Pin image**: lightweight always-on-top window (drag to move; Esc / double-click / right-click to close) with auto-dismissing status badge on copy/save; does not end the capture session
- **Image translation**: OCR boxes → offline translate → glyph-mask background-aware erase and redraw (preserves solid/gradient/inline-code backgrounds, inherits ink color/weight/alignment, reflows long translations by paragraph); result window supports mouse-wheel zoom, drag-pan, adaptive sizing, editable translations with “re-render”, copy translated / source / bilingual text, pin, and save
- **Session keep-alive**: OCR / translate hide the overlay first, then restore the same selection and annotations; pin leaves the overlay open
- **Multi-monitor + high-DPI**: with one monitor only that monitor is captured; with several, the overlay covers the whole virtual desktop so **a selection can span monitors**, captured in physical pixels and converted with the overlay window’s actual DPI under mixed scaling (e.g. 100% + 150%); the toolbar and scroll hint stay on the monitor holding the selection. Areas of the virtual desktop not covered by any monitor capture as black
- **WinRT Graphics Capture** (preferred, auto-fallback to GDI BitBlt on failure or blank/black frame): full-screen / active-window captures keep the cursor and composited content more reliably; multi-monitor virtual desktop, scroll tiles, and arbitrary rects stay on GDI. Export is SDR BGRA32; HDR displays are captured as FP16 scRGB and tone-mapped to SDR with the system SDR white level, avoiding washed-out 8-bit clipping. Needs Windows 10 1903+. See “Capture backends” below.

Settings, OCR, image translate, text translate, and download dialogs all share a light/dark adaptive **Fluent UI theme**. UI language follows PowerToys / OS by default (built-in English + Simplified Chinese) and can be switched immediately at the top of Settings → General or via AdditionalOptions `UiLanguage` (`system` / `en` / `zh-CN`).

## Requirements

- [PowerToys](https://github.com/microsoft/PowerToys) **≥ 0.100** (.NET 10 host)
- **x64** or **ARM64** PowerToys: the WeChat OCR native component is x64-only; ARM64 (or when selected) uses the built-in **PaddleOCR** or **Windows OCR**
- Windows 10 1903+ / Windows 11 (WPF plugin)

## Capture backends

| Path | Used for | Limits |
|------|----------|--------|
| **WinRT Graphics Capture** | Single-monitor full screen, active window (`CreateForMonitor` / `CreateForWindow`) | Win10 1903+; optional cursor; HDR→FP16 scRGB tone-mapped to SDR BGRA32; black/protected frames fall back to GDI |
| **GDI BitBlt** (fallback) | Virtual-desktop spanning, scroll tiles, rect crops, any WinRT failure | No hardware cursor composition; rect/scroll captures on HDR displays route through the WGC FP16 path |

On Windows, `CaptureFactory` returns `PreferWinRtCaptureService`: WinRT when possible, otherwise silent GDI fallback.

## Install

### Option 1: installer (recommended)

Download the installer matching your **Windows architecture** from [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) (installer builds are ReadyToRun-precompiled for faster startup):

| File | Arch | Contents |
|---|---|---|
| `Snip-Setup-<ver>-x64-slim.exe` | x64 | Slim build (includes PaddleOCR & Firefox NMT runtime); `wco_data` downloads on first WeChat OCR use |
| `Snip-Setup-<ver>-x64-full.exe` | x64 | slim + bundled `wco_data` (~61 MB) for offline WeChat OCR |
| `Snip-Setup-<ver>-arm64-slim.exe` | ARM64 | Same as x64-slim |
| `Snip-Setup-<ver>-arm64-full.exe` | ARM64 | Same as x64-full; WeChat OCR is x64-only so slim is recommended on ARM64 |

- **Prerequisite: PowerToys ≥ 0.100 must be installed** (the first .NET 10 host; this plugin targets `net10.0-windows`). Setup checks PowerToys presence and version; if missing or too old it points to [PowerToys Releases](https://github.com/microsoft/PowerToys/releases) / `winget install Microsoft.PowerToys` and exits.
- **Per-user, no admin rights (no UAC)**; installs to `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`.
- If PowerToys is running, setup asks before closing `PowerToys.exe` / `PowerToys.PowerLauncher` and restarts it from the same path afterwards (only if it was running). Uninstall does the same.
- The x64 and ARM64 installers are separate; setup refuses to run on the wrong architecture.
- **Upgrade**: run the newer installer directly. Old plugin files are removed before copying (slim and full can replace each other). Settings and downloaded data (`%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\` and `%LOCALAPPDATA%\firefoxnmt\models\`) are never deleted.
- **Uninstall**: remove *Snip for PowerToys Run* from Settings → Apps. Data is kept by default; uninstall asks whether to delete it too (default *No*). For a silent uninstall pass `/DELETEDATA` to delete it.
- **Firefox NMT language packs are not bundled in any installer**: packs download on demand into `%LOCALAPPDATA%\firefoxnmt\models\` on first translation (or can be pre-downloaded in the settings window).

### Option 2: extract the zip manually

1. Download `Snip-<ver>.zip` (slim, recommended) or `Snip-<ver>-full.zip` from [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases)
2. Place the extracted `Snip\` folder at:

```
%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\
```

(On PowerToys 0.9x and earlier: `%LOCALAPPDATA%\Microsoft\PowerToys\RunPlugins\`.)

3. Restart PowerToys

Typical layout:

```
Snip\
├── Community.PowerToys.Run.Plugin.Snip.dll
├── plugin.json
├── Images\…
├── Sdcb.SimdPaddleOCR*.dll                                     # built-in offline PaddleOCR (with models)
├── Microsoft.ML.OnnxRuntime.dll, ZstdSharp.dll, …              # in-process Firefox NMT runtime
├── WeChatOcr.dll, Google.Protobuf.dll, Newtonsoft.Json.dll     # WeChat OCR managed deps (both packs)
├── wco_data\…                                                  # full pack only; slim downloads on first WeChat OCR
└── zh-CN\….resources.dll
```

Loaded with `DynamicLoading`; `Wox.Plugin` and related assemblies come from PowerToys and are not copied into the plugin output.

## Usage

1. Open PowerToys Run and type `snip`
2. Choose **Region screenshot**, **Active window**, or **Full screen**, then annotate / scroll capture / GIF / OCR / translate / pin / copy / save
3. Or choose **Text translation** (or type `snip t Hello world` inline)
4. Or choose **Settings** (or use the context menu / `Ctrl+Shift+S`) for the dedicated settings window
5. If a global hotkey is configured, it starts a region capture directly

## Settings

### Dedicated settings window (recommended)

PowerToys Run → `snip` → **Settings**. Fluent sidebar navigation with **General / Hotkey / Translation / About** pages, an **Apply** button, live Local API start/stop with status, request metrics and endpoint listing, and a Firefox NMT language-pack manager. Saves atomically to PowerToys Run `settings.json`, kept in sync with the system settings page.

### PowerToys system settings page

PowerToys Settings → PowerToys Run → Snip **AdditionalOptions** also work. Main options:

| Option | Notes |
|--------|-------|
| Save folder | Empty → `Pictures\Snip` |
| Copy to clipboard after capture | On by default |
| Notify after copy | Off by default; shows a Run notification when copied |
| Auto-save after region capture | Off by default |
| Capture delay (ms) | Default 150, time for Run to hide; > 0 shows a countdown overlay |
| Scroll interval / max tiles | Default 200 ms / 200 tiles |
| UI language | `system` / `en` / `zh-CN` |
| Global hotkey | e.g. `Ctrl+Shift+S`; empty disables |
| OCR engine / PaddleOCR backend / Preload OCR / Windows OCR language | See “Text extraction (OCR)” below |
| Translation engine | `Firefox NMT (local offline, default)` / `Off` |
| Target language / Source language | Default target `简体中文`, source `auto` |
| Firefox NMT model folder / Offline mode / Idle unload (min) / Unload now | See “Translation” below; idle unload defaults to 10 min (also recycles `WeChatOCR.exe`) |
| Translation memory / Preload translation model | Both on by default |
| Local translation API (enable / port / token / allowed origins) | Off by default, port `17853`; token stored with Windows DPAPI (leaving empty on save in PowerToys settings keeps the existing token) |
| Check for plugin updates | Off by default; one quiet GitHub Releases lookup comparing latest tag to `plugin.json` |
| Verbose scroll logging | Off by default; enable for scroll diagnostics |

## Text extraction (OCR)

Three local engines feed both Text extraction and Image translation. Small selections (short edge < 128 px) are upscaled 2× before recognition and mapped back to source coordinates. Setting **OCR engine**:

| Option | Behavior |
|---|---|
| **Auto** (default) | x64 with the WeChat OCR component present (full pack or downloaded) → WeChat OCR; otherwise → Windows OCR (no download prompt) |
| **WeChat OCR** | Always WeChat OCR; the slim pack prompts to download the component on first use |
| **Windows OCR** | Always the built-in `Windows.Media.Ocr` (language configurable via `auto` or BCP-47 tag) |
| **PaddleOCR (built-in offline)** | Pure C# PP-OCRv6 with embedded models, no download, x64 and ARM64 |

ARM64 PowerToys uses PaddleOCR or Windows OCR (WeChat OCR ships x64 native binaries only).

The OCR result window scans **QR codes (including recursive multi-QR)** and **Code-128B barcodes** in parallel with OCR, and supports exporting line results with geometry as a **Markdown table** or **JSON** (`Ctrl+E`).

### PaddleOCR compute backend (AMD / NVIDIA / Intel GPU acceleration)

When PaddleOCR is selected, **PaddleOCR compute backend** is available:

| Option | Behavior |
|---|---|
| **CPU** (default) | Managed SIMD kernels, most stable, loads no graphics driver |
| **Auto** | Library heuristic: uses a GPU only when it benchmarks faster than the CPU |
| **Vulkan GPU** | Forces the system `vulkan-1.dll` (AMD / NVIDIA / Intel) |

Measured on a Ryzen 9 9900X + Radeon RX 9070, 3440×1440 screen with 60 text lines: CPU ~550 ms, Vulkan / Auto ~60 ms — about **8–9×** with identical output. Note that Vulkan loads the graphics driver and third-party Vulkan layers inside the PowerToys Run host process, so CPU stays the default and Vulkan is opt-in.

Setting **Preload OCR when snipping** (on by default): after the overlay’s first frame, the effective engine starts in the background (PaddleOCR CPU model load / WeChatOCR.exe child process / Windows OCR recognizer). **Vulkan/Auto GPU backends are not prewarmed during capture** (they load on first recognition) to avoid racing the overlay’s D3D composition.

### WeChat OCR

Uses the [WeChatOcr](https://www.nuget.org/packages/WeChatOcr/) NuGet package (see Acknowledgments). **WeChat app install is not required**.

- **Slim pack (default `Snip-<ver>.zip`)**: no `wco_data`; first WeChat OCR use prompts to download into `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\wco_data\` (download dialog can be minimized to the background)
- **Full pack**: ships `wco_data\` for offline OCR (~61 MB larger)
- **Download sources**: prefers [nuget.org](https://www.nuget.org/) flat container with fallback to [Azure CN mirror](https://nuget.cdn.azure.cn/); every source must pass the pinned SHA-256 (`OcrAssetsDownloader.ExpectedSha256`)
- **x64 only**; screenshots are passed as an uncompressed **BMP** temp file to `WeChatOCR.exe` (wrapper analysis: [`docs/wechatocr-optimization.md`](docs/wechatocr-optimization.md)); the child process is recycled by the idle-unload timer

### Windows OCR

- Built into Windows, no download, native on x64 and ARM64; Chinese accuracy is usually below WeChat OCR / PaddleOCR, and it does not return rotated quads
- Needs an installed OCR language: Settings → Time & language → Language & region → add the language and ensure its “Optical character recognition” feature is installed, or run in an elevated PowerShell `Add-WindowsCapability -Online -Name "Language.OCR~~~zh-CN~0.0.1.0"` and restart PowerToys
- Configurable via **Windows OCR language** (`auto` follows the Windows language list, or pick a specific BCP-47 tag such as `zh-Hans-CN`, `en-US`)
- Very tall scroll captures are recognized in strips

## Translation (Image / Text / Local API)

The plugin ships with **Firefox NMT** (Mozilla Bergamot / Marian ONNX) as the default built-in offline translator — no cloud API key required, with parallel ONNX inference and English-pivot multi-language support.

- **On-demand language packs**: automatically downloaded from Mozilla Remote Settings with SHA-256 verification and converted locally to ONNX, cached in `%LOCALAPPDATA%\firefoxnmt\models\` by default (custom folder, offline-only mode, and pack management are available in Settings)
- **Idle unload**: ONNX sessions and `WeChatOCR.exe` share the idle-unload timer (default 10 minutes, `0` disables); you can also unload manually from Settings
- **Preload translation model** (on by default): when the image-translate window opens, installed ONNX sessions prewarm in the background in parallel with OCR
- **Translation memory** (on by default): exact source→translation pairs are cached per engine + model + target language in `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\translation-memory.json` (LRU, up to 5000 entries); disable or clear in Settings

### Image translation

Reuses OCR line boxes with visual-line merging and paragraph layout: the erase pass builds a glyph mask from a local background model and **erases only stroke pixels** (exact plane reconstruction for flat/gradient surfaces, preserves inline-code/pill fills, falls back to Telea inpaint for photos), inherits ink color, weight, and alignment, and reflows long translations by paragraph.

The result window is **image-first** and supports:
- Mouse-wheel zoom, drag-pan, and adaptive window sizing
- Expanding “Edit translations” to tweak text and click **Re-render**
- Copy translated / source / bilingual text, copy image, pin image, and save image
- Cancel or `Esc` to abort while busy

### Text translation

Select **Text translation** in PowerToys Run, or type `snip t <text>` / `snip tr <text>` / `snip translate <text>` / `snip 翻译 <text>` to open the standalone translator window with auto source detection, multi-language selection, and one-click language swap.

### Local translation API (browser extensions / MTranServer-compatible)

Settings → Translation → **Local translation API**: toggle on to start immediately (default port `17853`), with live status, health test, request/segment counters, and endpoint listing right in the settings page. The server binds `127.0.0.1` only, supports HTTP/1.1 Keep-Alive (up to 32 concurrent requests, 64 connections, 2000 req/min), and shares the resident model and translation cache with the plugin.

Supports both the native endpoint and **MTranServer / popular browser extension** endpoints:

| Endpoint | Purpose |
|----------|---------|
| `POST /v1/translate`, `GET /v1/health` | Snip native batch translate & health check |
| `POST /translate`, `POST /translate/batch`, `POST /detect`, `GET /languages`, `GET /health`, `GET /version` | MTranServer-compatible endpoints |
| `POST /imme` | Immersive Translate |
| `POST /kiss` | Kiss Translator |
| `POST /deeplx`, `POST /deeplx/translate`, `POST /deeplx/{token}/translate` | DeepLX-compatible clients |
| `POST /hcfy` | Hcfy (划词翻译) |

```bash
curl -X POST http://127.0.0.1:17853/v1/translate \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"texts":["Hello world"],"target":"简体中文"}'
```

Security: constant-time token comparison (`Authorization: Bearer <token>`, `?token=<token>`, or DeepLX path token; persisted encrypted via Windows DPAPI), Host validation (DNS rebinding protection), optional Origin allowlist, and request body/text count/length caps. Full protocol: [`docs/local-translation-api.md`](docs/local-translation-api.md); minimal MV3 extension sample: [`samples/browser-extension`](samples/browser-extension).

## winget (draft)

[`winget/`](winget/) holds draft manifests for `Jotaro2025.PowerToysRunSnip` pointing at Release `Snip-Setup-<ver>-{x64,arm64}-slim.exe`. **Submit to [winget-pkgs](https://github.com/microsoft/winget-pkgs) only after assets exist and SHA256 values are filled**; see [`winget/README.md`](winget/README.md).

## Build, test & local deploy

Requires the .NET 10 SDK and an installed PowerToys (for `Wox.Plugin` etc.). For CI / no full install, use repo `build/PowerToysRefs` as `-p:PowerToysInstallDir=...` (see `.github/workflows/ci.yml`).

```powershell
dotnet build Community.PowerToys.Run.Plugin.Snip
# If PowerToys is elsewhere:
dotnet build Community.PowerToys.Run.Plugin.Snip -p:PowerToysInstallDir="D:\PowerToys"

dotnet test Community.PowerToys.Run.Plugin.Snip.UnitTests
```

For local development, use the deploy script (Release build, stop PowerToys, mirror to the plugin folder, and safely restart PowerToys when on an interactive desktop):

```powershell
.\scripts\deploy-local.ps1
# Slim deploy (without wco_data):
.\scripts\deploy-local.ps1 -ExcludeWeChatOcr
```

Built with the same rule set as PowerToys (StyleCop + .NET analyzers, nullable reference types enabled, warnings as errors).

## Pack & release

The version comes from `Version` in `plugin.json`; see [CHANGELOG.md](CHANGELOG.md) for changes. Pushing a `v<Version>` tag lets CI attach the artifacts to a GitHub Release.

```powershell
# Windows (local PowerToys, or -PowerToysInstallDir)
.\scripts\pack-release.ps1
.\scripts\pack-release.ps1 -PowerToysInstallDir "D:\PowerToys"
```

```bash
# Linux / CI cross-compile (EnableWindowsTargeting)
./scripts/pack-release.sh --powertoys-dir /path/to/PowerToysOrStubs
```

The script Release-builds, stages to `artifacts/staging/Snip/` (skips `.pdb`), self-checks key files, and produces:

- **`Snip-<Version>-slim.zip`** / **`Snip-<Version>.zip` (default, recommended)**: no `wco_data`; WeChat OCR downloads on demand
- **`Snip-<Version>-full.zip`**: includes `wco_data` for offline WeChat OCR

### Installers (Inno Setup)

Requires [Inno Setup](https://jrsoftware.org/isinfo.php) **6.5+** (`choco install innosetup` / `winget install JRSoftware.InnoSetup`).

```powershell
.\build\build-installer.ps1 -PowerToysInstallDir "D:\PowerToys"
# One arch / variant only: -Architectures x64 -Variants slim; explicit ISCC: -IsccPath "C:\...\ISCC.exe"
```

The script builds `win-x64` and `win-arm64`, stages the slim and full layouts, then compiles the four installers from `installer/Snip.iss` into `artifacts/installer/`. The version comes from `plugin.json` and is passed as `ISCC /DAppVersion=…`. On Linux ISCC can run under wine (pass the Windows-side path as `-IsccPath`).

CI (`.github/workflows/installer.yml`) builds the four installers and the zips on Windows and uploads them as artifacts; pushing a `v*` tag also attaches them to the GitHub Release.

Windows manual checklist: [docs/windows-e2e-checklist.md](docs/windows-e2e-checklist.md).

## Develop inside the PowerToys tree

To land the plugin in [microsoft/PowerToys](https://github.com/microsoft/PowerToys), copy `Community.PowerToys.Run.Plugin.Snip` under `src/modules/launcher/Plugins/` and replace the four `<Reference>` entries with a project reference:

```xml
<ItemGroup>
  <ProjectReference Include="..\..\Wox.Plugin\Wox.Plugin.csproj">
    <Private>false</Private>
  </ProjectReference>
</ItemGroup>
```

(`Wox.Plugin` transitively references `ManagedCommon`, `Common.UI`, `Settings.UI.Library`.)

## License

New code in this repository is released under the MIT License — see [LICENSE](LICENSE). Third-party licenses and usage limits are listed under Acknowledgments & Sources above.
