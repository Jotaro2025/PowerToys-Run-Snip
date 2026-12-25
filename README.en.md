# Snip — PowerToys Run Screenshot & Offline Translation Plugin

**[中文](README.md) | [English](README.en.md)**

A **screenshot & offline translation** plugin for PowerToys Run (the PowerToys launcher): region / active-window / full-screen capture, annotations, scroll capture, GIF recording, OCR text extraction, QR/barcode scanning, image translation, text translation, pin-to-screen, and a local translation API for browser extensions. Pure C#/WPF. Does **not** modify PowerToys and does **not** depend on the TDS binary.

Plugin metadata / version: [`plugin.json`](Community.PowerToys.Run.Plugin.Snip/plugin.json) (Author: Jotaro2025).

## Contents

- [Acknowledgments & Sources](#acknowledgments--sources) · [Features](#features) · [Requirements](#requirements) · [Capture backends](#capture-backends) · [Install](#install) · [Usage](#usage) · [Settings](#settings)
- [Text extraction (OCR)](#text-extraction-ocr) · [Translation](#translation-image--text--local-api) · [Known limitations](#known-limitations) · [winget](#winget)
- [Build, test & local deploy](#build-test--local-deploy) · [Pack & release](#pack--release) · [Develop inside the PowerToys tree](#develop-inside-the-powertoys-tree) · [License](#license)

## Acknowledgments & Sources

This plugin targets / depends on the official host and references the following projects’ ideas or packages. **Not affiliated with Microsoft** — community plugin.

| Project | Role | License / notes |
|---------|------|-----------------|
| **[microsoft/PowerToys](https://github.com/microsoft/PowerToys)** | PowerToys Run plugin host; references shipped assemblies such as `Wox.Plugin` | MIT |
| **[LdotJdot/TDS](https://github.com/LdotJdot/TDS)** ([`TDSAot/ScreenShot/`](https://github.com/LdotJdot/TDS/tree/main/TDSAot/ScreenShot)) | Region screenshot capture, overlay, annotation, and **scroll-capture stitching** ideas; this repo is a pure C#/WPF reimplementation for PowerToys Run | Does **not** depend on the TDS binary; does **not** modify PowerToys |
| **[Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR)** ([NuGet](https://www.nuget.org/packages/Sdcb.SimdPaddleOCR)) | Built-in offline OCR (pure C# PP-OCRv6 inference with embedded ChineseV6Tiny models, zero native dependencies) | Apache-2.0 |
| **[Sdcb.SimdCodecs](https://www.nuget.org/packages/Sdcb.SimdCodecs)** (incl. the Heif package) | Bundled pure-managed SIMD image codecs: real WebP encoding, TIFF/GIF saving, HEIC/HEIF and more on open | MIT (HEIF is upstream opt-in; HEVC patent notice, MIT conveys no patent licence) |
| **Mozilla Firefox Translations / Bergamot** (via [ONNX Runtime](https://github.com/microsoft/onnxruntime) & [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp)) | Default in-process offline neural machine translation (Firefox NMT); language packs download on demand from Mozilla Remote Settings with SHA-256 verification | Models download on demand and are **not bundled** |
| New code in this repo | Plugin itself | [MIT](LICENSE) |

## Features

In PowerToys Run, type the keyword `snip` for (icons adapt automatically to light/dark theme):

- **Region screenshot**: overlay selection + annotate / scroll capture / GIF recording / OCR / image translate / pin
- **Active window**: capture the current active window directly
- **Full screen**: capture the whole virtual desktop pre-selected (one monitor = that screen; with several monitors all of them are pre-selected and the selection can span monitors — gaps not covered by any monitor are black, drag to shrink the selection to drop them)
- **Repeat Last Selection**: capture again with the last confirmed region pre-selected (or type `snip repeat`); the selection is stored as physical pixels plus monitor identity — reused verbatim across DPI-only changes, scaled proportionally on resolution changes, clamped into the current desktop if its monitor was removed, and falls back to a region capture with a notice when nothing is stored yet
- **Text translation**: open the standalone text translator window, or type `snip t <text>`, `snip tr <text>`, `snip translate <text>`, or `snip 翻译 <text>` inline in Run; press Ctrl+Enter in the window to translate
- **Screenshot History**: confirmed / saved / copied images are kept (most recent 50, up to 200 MB, DPAPI-encrypted under LocalAppData, never synced) and can be reopened for editing, copied, saved, pinned or deleted; image files can also be dropped onto the history window to edit. Or type `snip history`. The history window searches by keyword (date / size / source, e.g. `2026-12`, `1920x1080`, `today`, `clipboard`). Off by default — enable it in settings; only newly captured screenshots are recorded (clipboard images, opened files and reopened entries are not). DPAPI only separates Windows users / offline disk access; programs running as your user can decrypt the files. Upgrading from a version where history defaulted on: if you already have history entries it stays on, otherwise it is turned off and you can re-enable it once in settings
- **Edit Clipboard Image**: open the clipboard image (or a copied image file) in the same editor as a screenshot — annotate / OCR / translate / pin / copy / save all work; or type `snip paste` / `snip clipboard`
- **Open Image File…**: edit PNG / JPEG / WebP / BMP / GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2 files (detected by file header, EXIF/TIFF orientation applied, first frame/page of multi-frame files); or type `snip open <path>`. WebP/HEIC/HEIF and friends use the bundled Sdcb.SimdCodecs codec, no Windows codec extension needed
- **Settings**: opens the Fluent-styled dedicated Snip settings window (also via the context-menu gear action, or `Ctrl+Shift+S` on a `snip` result in Run — that is a Run-local context accelerator, not a global hotkey; do not also assign `Ctrl+Shift+S` to a global action below: settings validation rejects that reserved combination outright (and registration refuses it too if settings.json was hand-edited, with a notification), so the global registration can never intercept the Run accelerator)

You can also configure **global hotkeys** in settings — one each for region / full screen / active window / screenshot history / clipboard-image edit / repeat last selection (all disabled by default; empty disables that action; the same combination cannot be assigned to two actions and the settings page checks this live and blocks saving. Combinations already owned by other apps or PowerToys itself cannot be detected in advance; a registration failure is reported and affects only that action; the Run-local settings accelerator `Ctrl+Shift+S` is reserved and rejected by validation, see above); delayed captures show a visible countdown overlay.

### Region editor

- Drag to select, eight-handle resize, magnifier HUD, and live size tip (floating label above the selection shows physical-pixel size)
- **Fixed aspect-ratio lock**: toolbar ratio chip or the `R` key cycles Free / 16:9 / 4:3 / 1:1 / custom (choose before dragging; right-click the ratio chip (or Shift+Enter while it is focused) to enter a custom width:height such as `21:9` (the default)); drag-create and eight-handle resize keep the ratio and stay inside the overlay (or the image bounds when editing an existing image); switching ratio with a selection up shrinks it around its center. Holding `Shift` while dragging temporarily locks 1:1 (a toolbar-locked ratio takes precedence)
- **9 annotation tools**: rectangle, ellipse, arrow, line, pen, translucent highlight, numbered step, text, mosaic (cycles pixelate / Gaussian blur / solid fill on click)
- 7-color palette + **custom color picker** (HSV / hex / RGB; the 8 most recent custom colors persist and show in the toolbar) + 4 stroke widths (remembers last used color and width); undo / redo. Text annotations can carry a **rounded background** (toolbar `T` toggle or `Shift+T`; color/opacity in settings; captured at create/edit time so old text is not restyled). **Text annotations are multi-line** (`Shift+Enter` for a new line while editing, `Enter` commits, `Esc` cancels the edit; Delete / Ctrl+C/Z/Y/S act on the text box only, never the whole image) with **adjustable font size** (toolbar `A-` / `A+` or `Ctrl+=` / `Ctrl+-`, 12–64 presets; the size is stored on the annotation, adjusting with a text annotation selected restyles it undoably, and export matches the editor)
- Export formats: **PNG (default) / JPEG / WebP (shares the JPEG quality setting, default 92) / BMP / TIFF / GIF**; the **default save format** setting decides what auto-save writes and what save dialogs preselect, and **open folder after saving** (off by default) opens the containing folder with the file selected. WebP/TIFF/GIF encode through the bundled Sdcb.SimdCodecs codec (pure-managed SIMD), so WebP saves on stock Windows with no codec extension installed
- **Save file-name template**: editable in settings with live preview; placeholders `{date}` `{time}` `{datetime}` `{ms}` `{width}` `{height}` `{seq}` / `{seq:000}`, applied to auto-save and every Save-As default name; invalid characters become `_`, collisions take the next sequence/suffix and never overwrite (concurrent saves racing for the same sequence move on to the next one). The settings preview always shows `{seq}` as 1; the saved file uses the first free sequence. Empty keeps `snapshot_yyyyMMdd_HHmmss_fff`
- **Export beautification** (off by default): padding (32px) / corner radius (12px) / shadow / background (white; empty = transparent). Applies to confirm / copy / save (including auto-save); screenshot history keeps the un-beautified original, beautified once on re-confirm without stacking; OCR, image translate and pinning keep exact pixels
- Shortcuts: Enter finish, Esc cancel, right-click cancel, Ctrl+C copy, Ctrl+S save, Ctrl+Z undo, Ctrl+Y redo, Delete remove selected annotation, R cycle aspect-ratio lock, Shift while dragging for temporary 1:1, **arrow keys nudge the selection 1px (Ctrl 10px, Shift resizes, Ctrl+Shift resizes 10px; ratio lock is kept)**, C copy magnifier color (hex), Shift+C copy color (RGB); **1–9, 0 pick tools** (select/rectangle/ellipse/arrow/line/pen/text/highlight/step/mosaic), **Shift+1–7 pick a color, Shift+8 custom color**, **[ / ] stroke width**, **Ctrl+= / Ctrl+- text size**, **O extract text, Q scan QR, T image translate, P pin, G scroll capture, Shift+G scroll up, Shift+R record GIF, Shift+T text background**, and **? or F1** (or the toolbar ? button) opens shortcut help. Toolbar buttons are Tab-focusable with arrow-key navigation and Enter/Space activation, and carry screen-reader names matching their tooltips (including the shortcut)
- **Scroll capture** (UX from TDS): after selecting a region, click **Scroll capture** — hole-punches the overlay, auto-scrolls with live preview, and stitches once on Done/Save. Wheel prefers `SendInput(MOUSEEVENTF_WHEEL)` (works with Chromium/Edge), then falls back to UIA / `WM_MOUSEWHEEL`; overlay is session-hidden once to reduce flicker; mid-stop via floating **Stop** strip / Esc / Space keeps frames already captured. Retained raw tiles have a 256 MiB budget; capture stops with a save hint at the memory or stitched-height limit
- **GIF recording**: built-in zero-dependency GIF89a encoder; scales the selection proportionally to a max dimension of 960 px (configurable 240-2560), targets an 80 ms sampling interval (configurable 20-1000), and records actual capture timing for playback. Use the floating **Stop** strip / Esc / Space to save. Capture saves automatically at 300 frames (configurable 10-600) or its 24–256 MiB retained-frame budget. A pending save blocks another recording; closing the snip window cancels capture and encoding
- **Text extraction (OCR) & barcode scanning**: runs OCR in parallel with zero-dependency QR code (including recursive multi-QR) and Code-128B barcode scanning; editable result window with copy (`Ctrl+C`) and Markdown table / JSON export (`Ctrl+E`); closing returns to the overlay
- **Pin image**: lightweight always-on-top window (drag to move; Esc / double-click / right-click to close; Ctrl+C copy, Ctrl+S save, Ctrl+T toggle click-through, Ctrl+0 reset zoom and opacity) with auto-dismissing status badge on copy/save; does not end the capture session
- **Image translation**: OCR boxes → offline translate → glyph-mask background-aware erase and redraw (preserves solid/gradient/inline-code backgrounds, inherits ink color/weight/alignment, reflows long translations by paragraph); result window supports mouse-wheel zoom, drag-pan, adaptive sizing, editable translations with “re-render”, copy translated / source / bilingual text, pin, and save (Ctrl+S; Ctrl+0 resets zoom to fit)
- **Session keep-alive**: OCR / translate hide the overlay first, then restore the same selection and annotations; pin leaves the overlay open
- **Multi-monitor + high-DPI**: with one monitor only that monitor is captured; with several, the overlay covers the whole virtual desktop so **a selection can span monitors**, captured in physical pixels and converted with the overlay window’s actual DPI under mixed scaling (e.g. 100% + 150%); the toolbar and scroll hint stay on the monitor holding the selection. Areas of the virtual desktop not covered by any monitor capture as black
- **WinRT Graphics Capture** (preferred, auto-fallback to GDI BitBlt on failure or blank/black frame): full-screen / active-window captures keep the cursor and composited content more reliably; multi-monitor virtual desktop, scroll tiles, and arbitrary rects stay on GDI. Export is SDR BGRA32; HDR displays are captured as FP16 scRGB and tone-mapped to SDR with the system SDR white level, avoiding washed-out 8-bit clipping. The plugin needs Windows 10 2004 (19041)+. See “Capture backends” below.

Settings, OCR, image translate, and text translate all share a light/dark adaptive **Fluent UI theme**. UI language follows PowerToys / OS by default (built-in English + Simplified Chinese) and can be switched immediately at the top of Settings → General or via AdditionalOptions `UiLanguage` (`system` / `en` / `zh-CN`).

## Requirements

- [PowerToys](https://github.com/microsoft/PowerToys) **≥ 0.100** (.NET 10 host)
- **x64** or **ARM64** PowerToys: the built-in **PaddleOCR** (pure C#, embedded models) runs offline on both architectures
- Windows 10 2004 (19041)+ / Windows 11 (WPF plugin; the installer declares `MinVersion=10.0.19041`)

## Capture backends

| Path | Used for | Limits |
|------|----------|--------|
| **WinRT Graphics Capture** | Single-monitor full screen, active window (`CreateForMonitor` / `CreateForWindow`) | Plugin needs Win10 2004 (19041)+; optional cursor; HDR→FP16 scRGB tone-mapped to SDR BGRA32; black/protected frames fall back to GDI |
| **GDI BitBlt** (fallback) | Virtual-desktop spanning, scroll tiles, rect crops, any WinRT failure | No hardware cursor composition; rect/scroll captures on HDR displays route through the WGC FP16 path |

On Windows, `CaptureFactory` returns `PreferWinRtCaptureService`: WinRT when possible, otherwise silent GDI fallback.

## Install

### Option 1: installer (recommended)

Download the installer matching your **Windows architecture** from [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) (installer builds are ReadyToRun-precompiled for faster startup):

| File | Arch | Contents |
|---|---|---|
| `Snip-Setup-<ver>-x64.exe` | x64 | Includes PaddleOCR & Firefox NMT runtime |
| `Snip-Setup-<ver>-arm64.exe` | ARM64 | Same as x64 |

- **Prerequisite: PowerToys ≥ 0.100 must be installed** (the first .NET 10 host; this plugin targets `net10.0-windows`). Setup checks PowerToys presence and version; if missing or too old it points to [PowerToys Releases](https://github.com/microsoft/PowerToys/releases) / `winget install Microsoft.PowerToys` and exits.
- **Per-user, no admin rights (no UAC)**; installs to `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`.
- If PowerToys is running, interactive setup asks before closing `PowerToys.exe` / `PowerToys.PowerLauncher` and restarts it from the same path afterwards (only if it was running). Uninstall does the same. **Silent setup/uninstall never force-closes PowerToys**: it exits without changing anything while PowerToys runs — exit PowerToys and retry, or pass `/CLOSEPOWERTOYS` to explicitly allow closing and restarting it.
- The x64 and ARM64 installers are separate; setup refuses to run on the wrong architecture.
- **Upgrade**: run the newer installer directly. The old plugin folder is renamed aside first, deleted on success, and restored automatically if the upgrade fails or is cancelled. Settings and downloaded data (`%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\` and `%LOCALAPPDATA%\firefoxnmt\models\`) are never deleted.
- **Uninstall**: remove *Snip for PowerToys Run* from Settings → Apps. Data is kept by default; uninstall asks whether to delete it too (default *No*). For a silent uninstall pass `/DELETEDATA` to delete it.
- **Firefox NMT language packs are not bundled in any installer**: packs download on demand into `%LOCALAPPDATA%\firefoxnmt\models\` on first translation (or can be pre-downloaded in the settings window).

### Option 2: extract the zip manually

1. Download `Snip-<ver>.zip` from [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases)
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
├── Community.PowerToys.Run.Plugin.Snip.deps.json               # DynamicLoading dependency manifest; without it NuGet deps cannot resolve
├── plugin.json
├── Images\…
├── Sdcb.SimdPaddleOCR.dll                                     # built-in offline PaddleOCR core
├── Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny.dll                 # PP-OCRv6 tiny models (embedded; plus ModelProvider / TextLineOrientation Sdcb assemblies)
├── Sdcb.SimdCodecs.dll, Sdcb.SimdCodecs.Abstractions.dll, Sdcb.SimdCodecs.Bmp.dll, Sdcb.SimdCodecs.Color.Icc.dll, Sdcb.SimdCodecs.Gif.dll, Sdcb.SimdCodecs.Heif.dll, Sdcb.SimdCodecs.Ico.dll, Sdcb.SimdCodecs.Jbig2.dll, Sdcb.SimdCodecs.Jpeg.dll, Sdcb.SimdCodecs.Jpeg.GainMap.dll, Sdcb.SimdCodecs.Jpeg2000.dll, Sdcb.SimdCodecs.Png.dll, Sdcb.SimdCodecs.Pnm.dll, Sdcb.SimdCodecs.Qoi.dll, Sdcb.SimdCodecs.Tiff.dll, Sdcb.SimdCodecs.Webp.dll  # bundled Sdcb.SimdCodecs codecs (16 pure-managed DLLs)
├── Microsoft.ML.OnnxRuntime.dll, ZstdSharp.dll, …              # in-process Firefox NMT runtime
├── runtimes\win-x64\native\onnxruntime.dll                     # ONNX Runtime native (the zip also carries the win-arm64 copy)
├── runtimes\win-arm64\native\onnxruntime.dll
└── zh-CN\….resources.dll
```

Loaded with `DynamicLoading`; `Wox.Plugin` and related assemblies come from PowerToys and are not copied into the plugin output. The pack scripts self-check that every required library named in `deps.json` (ONNX Runtime, Sdcb.SimdPaddleOCR, the ChineseV6Tiny model, the 16 Sdcb.SimdCodecs DLLs, ZstdSharp) is listed and its assemblies are staged, and fail the pack otherwise.

## Usage

1. Open PowerToys Run and type `snip`
2. Choose **Region screenshot**, **Active window**, or **Full screen**, then annotate / scroll capture / GIF / OCR / translate / pin / copy / save
3. Or choose **Text translation** (or type `snip t Hello world` / `snip 翻译 Hello world` inline)
   Or choose **Edit Clipboard Image** (`snip paste`) / **Open Image File…** (`snip open <path>`) to re-edit an existing image in the same editor (large images preview scaled down, export keeps the original resolution; the selection can crop but never extends past the image)
4. Or choose **Settings** (or use the context menu / `Ctrl+Shift+S`) for the dedicated settings window
5. If global hotkeys are configured, they trigger their actions directly (region / full screen / window / history / clipboard edit / repeat last selection)

## Settings

### Dedicated settings window (recommended)

PowerToys Run → `snip` → **Settings**. Fluent 2 sidebar navigation with **General / Save & export / Annotate & beautify / Hotkey / OCR & translate / About** pages (seamless integrated title bar and clickable file-name template chips), an **Apply** button, live export-beautify preview, live Local API start/stop with status, request metrics and endpoint listing, and a Firefox NMT language-pack manager. Saves atomically to PowerToys Run `settings.json`, kept in sync with the system settings page.

### PowerToys system settings page

PowerToys Settings → PowerToys Run → Snip **AdditionalOptions** also work. Main options:

| Option | Notes |
|--------|-------|
| Save folder | Empty → `Pictures\Snip` |
| Copy to clipboard after capture | On by default |
| Notify after copy | Off by default; shows a Run notification when copied |
| Auto-save after region capture | Off by default |
| Save file-name template | Empty keeps `snapshot_yyyyMMdd_HHmmss_fff`; placeholders see "Region editor" above |
| Default save format / open folder after saving | PNG by default (auto-save + save-dialog preselection); open-folder off by default |
| JPEG / WebP quality | Default 92 |
| GIF frame interval / max dimension / max frames | Default 80 ms / 960 px / 300 frames |
| Text annotation background (toggle / color / opacity) | Off by default; color `#000000`, opacity 55% |
| Export beautification (toggle / padding / corner radius / shadow / background) | Off by default; padding 32px, radius 12px, shadow on, background `#FFFFFF` (empty = transparent) |
| Keep screenshot history | Off by default (opt-in); new captures only; most recent 50 / 200 MB, DPAPI-encrypted under LocalAppData; disable or clear in the dedicated settings window |
| Capture delay (ms) | Default 150, time for Run to hide; > 0 shows a countdown overlay |
| Scroll interval / max tiles | Default 200 ms / 200 tiles |
| UI language | `system` / `en` / `zh-CN` |
| Global hotkeys (six actions) | One each for region (legacy `GlobalHotkey` key) / full screen / active window / screenshot history / clipboard-image edit / repeat last selection, e.g. `Ctrl+Alt+A` (the Run-local settings accelerator `Ctrl+Shift+S` is reserved and rejected); empty disables that action, all off by default; intra-plugin conflicts are checked live in the dedicated settings window, external ownership is reported on registration failure |
| PaddleOCR backend / Preload OCR | See “Text extraction (OCR)” below |
| Translation engine | `Firefox NMT (local offline, default)` / `Off` |
| Target language / Source language | Default target `简体中文`, source `auto` |
| Firefox NMT model folder / Offline mode / Idle unload (min) / Unload now | See “Translation” below; idle unload defaults to 10 min |
| Translation memory / Preload translation model | Both on by default |
| Local translation API (enable / port / token / allowed origins) | Off by default, port `17853`; token stored with Windows DPAPI (leaving empty on save in PowerToys settings keeps the existing token) |
| Check for plugin updates | Off by default; quiet GitHub Releases lookup comparing latest tag to `plugin.json`, failures retry with backoff (30 s / 2 min / 10 min), no re-check within 24 h of a success |
| Verbose scroll logging | Off by default; enable for scroll diagnostics |

## Text extraction (OCR)

OCR runs locally via the built-in **PaddleOCR**, feeding both Text extraction and Image translation. Small selections (short edge < 128 px) are upscaled 2× before recognition and mapped back to source coordinates.

| Engine | Behavior |
|---|---|
| **PaddleOCR (built-in offline)** | Pure C# PP-OCRv6 with embedded models, no download, x64 and ARM64 |

The OCR result window scans **QR codes (including recursive multi-QR)** and **Code-128B barcodes** in parallel with OCR, and supports exporting line results with geometry as a **Markdown table** or **JSON** (`Ctrl+E`).

### PaddleOCR compute backend (AMD / NVIDIA / Intel GPU acceleration)

The **PaddleOCR compute backend** is configurable:

| Option | Behavior |
|---|---|
| **CPU** (default) | Managed SIMD kernels, most stable, loads no graphics driver |
| **Auto** | Library heuristic: uses a GPU only when it benchmarks faster than the CPU |
| **Vulkan GPU** | Forces the system `vulkan-1.dll` (AMD / NVIDIA / Intel) |

Measured on a Ryzen 9 9900X + Radeon RX 9070, 3440×1440 screen with 60 text lines: CPU ~550 ms, Vulkan / Auto ~60 ms — about **8–9×** with identical output. Note that Vulkan loads the graphics driver and third-party Vulkan layers inside the PowerToys Run host process, so CPU stays the default and Vulkan is opt-in.

Setting **Preload OCR when snipping** (on by default): after the overlay’s first frame, the PaddleOCR CPU model loads in the background. **Vulkan/Auto GPU backends are not prewarmed during capture** (they load on first recognition) to avoid racing the overlay’s D3D composition.

## Translation (Image / Text / Local API)

The plugin ships with **Firefox NMT** (Mozilla Bergamot / Marian ONNX) as the default built-in offline translator — no cloud API key required, with parallel ONNX inference and English-pivot multi-language support.

- **On-demand language packs**: automatically downloaded from Mozilla Remote Settings with SHA-256 verification (registry fetched over HTTPS from fixed Mozilla hosts, attachment hashes/sizes and the converted model verified at each step; the registry response itself is not signature-verified — see the trust-root note on `MozillaModelManager`; downloads are cancellable) and converted locally to ONNX, cached in `%LOCALAPPDATA%\firefoxnmt\models\` by default (custom folder, offline-only mode, and pack management are available in Settings)
- **Idle unload**: ONNX sessions unload after the idle-unload timer (default 10 minutes, `0` disables); you can also unload manually from Settings
- **Preload translation model** (on by default): when the image-translate window opens, installed ONNX sessions prewarm in the background in parallel with OCR
- **Translation memory** (on by default): exact source→translation pairs are cached per engine + model + target language in `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\translation-memory.json` (LRU, up to 5000 entries); disable or clear in Settings. Nothing readable is stored: keys are HMAC-SHA-256 under a per-install random salt (itself DPAPI-encrypted in a sibling `.salt` file, so guessed source text cannot be verified offline) and translations are DPAPI-encrypted; legacy plaintext/unsalted caches migrate on load, and if encryption fails the old plaintext file is deleted rather than left readable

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

Settings → Translation → **Local translation API**: toggle on to start immediately (default port `17853`), with live status, health test, request/segment counters, and endpoint listing right in the settings page. The server binds `127.0.0.1` only, supports HTTP/1.1 Keep-Alive (up to 8 concurrent requests, 32 connections, 300 req/min), and shares the resident model and translation cache with the plugin.

Supports both the native endpoint and **MTranServer / popular browser extension** endpoints:

| Endpoint | Purpose |
|----------|---------|
| `POST /v1/translate`, `GET /v1/health` | Snip native batch translate & health check |
| `POST /translate`, `POST /translate/batch`, `POST /detect`, `GET /languages`, `GET /health`, `GET /version` | MTranServer-compatible endpoints |
| `POST /imme` | Immersive Translate |
| `POST /kiss` | Kiss Translator |
| `POST /deeplx`, `POST /deeplx/translate` | DeepLX-compatible clients |
| `POST /hcfy` | Hcfy (划词翻译) |

```bash
curl -X POST http://127.0.0.1:17853/v1/translate \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"texts":["Hello world"],"target":"简体中文"}'
```

Security: constant-time token comparison (**`Authorization: Bearer <token>` header only — never put the token in the URL**; `?token=` and path tokens are no longer accepted; persisted encrypted via Windows DPAPI), Host validation (DNS rebinding protection), optional Origin allowlist, and request body/text count/length caps; the unauthenticated surface (liveness/preflight/failed auth) is rate-limited separately from authorized translation. The token is masked in Settings by default, and if DPAPI cannot decrypt the stored token no replacement is silently generated over it — regenerate explicitly. Full protocol: [`docs/local-translation-api.md`](docs/local-translation-api.md); minimal MV3 extension sample: [`samples/browser-extension`](samples/browser-extension).

## Known limitations

- **PaddleOCR only**: WeChat OCR and Windows OCR were removed; there is no engine choice, and the OCR engine option in old settings no longer has any effect.
- **Screenshot history**: off by default and records only newly captured confirmed/saved/copied images; DPAPI only separates Windows users, so programs running as your user can decrypt entries; oversized captures (>100 MP or edge >32767 px) are not recorded.
- **Editing an existing image**: scroll capture / GIF / window snapping are disabled in this mode; oversized images (>100 MP, edge >32767 px, or file >200 MB) are refused; AVIF cannot be opened yet, and HEIC/HEIF is decode-only (no HEIC/HEIF saving).
- **Global hotkeys**: combinations already owned by other apps or PowerToys itself cannot be detected in advance; a registration failure is reported and affects only that action. Do not take over the Run-local settings accelerator `Ctrl+Shift+S`.
- **Local translation API**: the token is accepted only via the `Authorization: Bearer <token>` header; clients that cannot send custom headers cannot authenticate.
- **Multi-monitor gaps**: areas of the virtual desktop not covered by any monitor capture as black.

## winget

[`winget/`](winget/) holds manifests for `Jotaro2025.PowerToysRunSnip`: the 1.7.0 manifests carry real SHA256 hashes and are ready to submit to [winget-pkgs](https://github.com/microsoft/winget-pkgs); the 1.8.0 manifests are generated after the Release assets exist, following [`winget/README.md`](winget/README.md) (installers are `Snip-Setup-<ver>-{x64,arm64}.exe`, no slim/full variants).

## Build, test & local deploy

Requires the .NET 10 SDK. All three projects plus `scripts/pack-release.ps1`, `build/build-installer.ps1`, and `scripts/deploy-local.ps1`'s build step now default to the checked-in `build/PowerToysRefs` compile-time references (PowerToys 0.97.0), so builds succeed with zero conflicts on both PowerToys 0.100–0.102 (.NET 10) and 0.103+ (.NET 11) machines; see [`build/PowerToysRefs/README.md`](build/PowerToysRefs/README.md). Command Palette (CmdPal) evaluation is documented in [`docs/cmdpal-evaluation.md`](docs/cmdpal-evaluation.md).

All three projects enable NuGet lock files (`RestorePackagesWithLockFile`), and the `packages.lock.json` next to each project is committed to pin transitive versions; after adding or upgrading a dependency, re-run `dotnet restore` and commit the updated lock files. Both CI and local builds enforce lock files via `-p:RestoreLockedMode=true`.

```powershell
dotnet build Community.PowerToys.Run.Plugin.Snip
# If PowerToys is elsewhere:
dotnet build Community.PowerToys.Run.Plugin.Snip -p:PowerToysInstallDir="D:\PowerToys"

dotnet test Community.PowerToys.Run.Plugin.Snip.UnitTests
```

For local development, use the deploy script (Release build, stop PowerToys, mirror to the plugin folder, and safely restart PowerToys when on an interactive desktop):

```powershell
.\scripts\deploy-local.ps1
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

- **`Snip-<Version>.zip`**

### Installers (Inno Setup)

Requires [Inno Setup](https://jrsoftware.org/isinfo.php) **6.5+** (`choco install innosetup` / `winget install JRSoftware.InnoSetup`).

```powershell
.\build\build-installer.ps1 -PowerToysInstallDir "D:\PowerToys"
# One arch only: -Architectures x64; explicit ISCC: -IsccPath "C:\...\ISCC.exe"
```

The script builds `win-x64` and `win-arm64`, stages each layout, then compiles the two installers from `installer/Snip.iss` into `artifacts/installer/`. The version comes from `plugin.json` and is passed as `ISCC /DAppVersion=…`. On Linux ISCC can run under wine (pass the Windows-side path as `-IsccPath`).

CI (`.github/workflows/installer.yml`) builds the two installers and the zip on Windows and uploads them as artifacts; pushing a `v*` tag also generates `SHA256SUMS.txt`, attaches build-provenance attestations, and publishes them to the GitHub Release.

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
