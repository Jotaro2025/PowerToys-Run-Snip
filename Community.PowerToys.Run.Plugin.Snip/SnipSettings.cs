// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.IO;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip;

/// <summary>
/// Plugin options, persisted by PowerToys Run through the additional options
/// of <see cref="Wox.Plugin.ISettingProvider"/> and the dedicated settings window.
/// </summary>
public sealed class SnipSettings
{
    /// <summary>Directory auto-saved screenshots go to. Empty = Pictures\Snip.</summary>
    public string SaveDirectory { get; set; } = string.Empty;

    /// <summary>Copy the screenshot to the clipboard after confirming.</summary>
    public bool CopyAfterCapture { get; set; } = true;

    /// <summary>Show a PowerToys Run notification after a copy-to-clipboard capture (default off).</summary>
    public bool NotifyOnCopy { get; set; }

    /// <summary>Save the screenshot to <see cref="SaveDirectory"/> after confirming.</summary>
    public bool AutoSaveAfterCapture { get; set; }

    /// <summary>
    /// File-name template for auto-save and the Save-As default name
    /// (placeholders: <c>{date}</c>, <c>{time}</c>, <c>{datetime}</c>,
    /// <c>{ms}</c>, <c>{width}</c>, <c>{height}</c>, <c>{seq}</c>; see
    /// <c>Services.FileNameTemplate</c>). Empty = the historical
    /// <c>snapshot_yyyyMMdd_HHmmss_fff</c> name.
    /// </summary>
    public string FileNameTemplate { get; set; } = string.Empty;

    /// <summary>JPEG encode quality (1-100) for Save-As JPEG. Default 92, the previous hard-coded value.</summary>
    public int JpegQuality { get; set; } = 92;

    /// <summary>
    /// Format auto-save writes and save dialogs preselect. Default PNG,
    /// the previous hard-coded behavior; a settings file from an older
    /// version has no such key and keeps PNG.
    /// </summary>
    public ImageFileFormat DefaultSaveFormat { get; set; } = ImageFileFormat.Png;

    /// <summary>Open the containing folder (file selected) after a save. Default off.</summary>
    public bool OpenFolderAfterSave { get; set; }

    /// <summary>Target milliseconds between recorded GIF frames (20-1000). Default 80, the previous hard-coded value.</summary>
    public int GifFrameIntervalMs { get; set; } = 80;

    /// <summary>Longest GIF output edge in pixels (240-2560); larger selections scale down. Default 960.</summary>
    public int GifMaxDimension { get; set; } = 960;

    /// <summary>Maximum frames in one GIF recording (10-600). Default 300.</summary>
    public int GifMaxFrames { get; set; } = 300;

    /// <summary>
    /// Keep newly captured images in the local screenshot history (most
    /// recent 50, DPAPI-encrypted under LocalAppData; see
    /// <see cref="Services.ScreenshotHistoryStore"/>). Default OFF: history
    /// persists screenshots to disk, so it is opt-in — a fresh install and
    /// an upgrade whose settings never explicitly enabled it record
    /// nothing. Only fresh captures are recorded; clipboard images, opened
    /// files and reopened history entries are not. DPAPI CurrentUser keeps
    /// the files from other Windows users / offline disk reads, but any
    /// process running as the same user can decrypt them, so this is not
    /// protection against same-user code. Turning it off stops new
    /// recording (including captures already queued for recording);
    /// existing entries stay until cleared. Legacy persisted values are
    /// migrated by
    /// <see cref="Services.SnipSettingsPersister.MigrateLegacyHistoryDefault"/>:
    /// older versions wrote the then-default <c>true</c> into settings on
    /// any settings save, which is indistinguishable from an explicit
    /// opt-in, so a legacy <c>true</c> is only kept when history entries
    /// already exist.
    /// </summary>
    public bool HistoryEnabled { get; set; }

    /// <summary>
    /// Auto-expire unpinned screenshot history entries older than this many
    /// days (0-3650; 0 = never expire). Pinned/starred entries are exempt.
    /// </summary>
    public int HistoryRetentionDays { get; set; }

    /// <summary>Delay before the capture starts, giving PowerToys Run time to hide.</summary>
    public int CaptureDelayMs { get; set; } = 150;

    /// <summary>Milliseconds between scroll-capture wheel ticks (50–1000).</summary>
    public int ScrollIntervalMs { get; set; } = 200;

    /// <summary>Maximum raw tiles kept during one scroll session (10–500).</summary>
    public int ScrollMaxTiles { get; set; } = 200;

    /// <summary>
    /// Global hotkey to start a region snip without typing in Run
    /// (e.g. <c>Ctrl+Alt+A</c>). Empty = disabled (default). <c>Ctrl+Shift+S</c> is
    /// reserved for the Run settings accelerator and rejected by validation.
    /// </summary>
    public string GlobalHotkey { get; set; } = string.Empty;

    /// <summary>Global hotkey for full-screen capture. Empty = disabled (default).</summary>
    public string FullScreenHotkey { get; set; } = string.Empty;

    /// <summary>Global hotkey for active-window capture. Empty = disabled (default).</summary>
    public string WindowHotkey { get; set; } = string.Empty;

    /// <summary>Global hotkey to open the screenshot history. Empty = disabled (default).</summary>
    public string HistoryHotkey { get; set; } = string.Empty;

    /// <summary>Global hotkey to edit the clipboard image. Empty = disabled (default).</summary>
    public string ClipboardHotkey { get; set; } = string.Empty;

    /// <summary>Global hotkey to repeat the last selection. Empty = disabled (default).</summary>
    public string RepeatSelectionHotkey { get; set; } = string.Empty;

    /// <summary>
    /// OCR engine for text extraction and image translate. PaddleOCR is the
    /// only engine; kept so legacy persisted values can be migrated to
    /// <see cref="OcrEngineKind.SimdPaddle"/> on load (see
    /// <see cref="OcrEngineKind"/>).
    /// </summary>
    public OcrEngineKind OcrEngine { get; set; } = OcrEngineKind.SimdPaddle;

    /// <summary>
    /// Warm PaddleOCR when the snip overlay opens, so the first recognition
    /// after the selection does not pay the model startup cost. Default on.
    /// Only the CPU backend is prewarmed; GPU backends load on first use.
    /// </summary>
    public bool PrewarmOcrOnCapture { get; set; } = true;

    /// <summary>
    /// Compute backend for the PaddleOCR engine (see <see cref="OcrBackendKind"/>).
    /// Defaults to CPU so an upgrade never starts loading a graphics driver in
    /// the host process until the user explicitly opts in.
    /// </summary>
    public OcrBackendKind OcrBackend { get; set; } = OcrBackendKind.Cpu;

    /// <summary>Translator used by the image-translate toolbar action (defaults to Firefox NMT).</summary>
    public TranslatorProvider TranslatorProvider { get; set; } = TranslatorProvider.FirefoxNmt;

    /// <summary>Target language name passed to the translator (free text).</summary>
    public string TargetLanguage { get; set; } = "简体中文";

    /// <summary>
    /// Reuse exact source→translation pairs across captures (disk translation
    /// memory). Same-provider/model/target only; default on.
    /// </summary>
    public bool TranslationCacheEnabled { get; set; } = true;

    /// <summary>
    /// Start loading the in-process Firefox NMT model as soon as the image-translate
    /// window opens (in parallel with OCR) instead of waiting for the first
    /// translation request. Default on.
    /// </summary>
    public bool PrewarmTranslatorOnTranslate { get; set; } = true;

    /// <summary>
    /// Expose the in-process Firefox NMT translator on a loopback HTTP endpoint
    /// for browser extensions. Off by default (network surface).
    /// </summary>
    public bool LocalApiEnabled { get; set; }

    /// <summary>Loopback port for the local translation API (1024–65535).</summary>
    public int LocalApiPort { get; set; } = 17853;

    /// <summary>Bearer token required by the local translation API.</summary>
    public string LocalApiToken { get; set; } = string.Empty;

    /// <summary>
    /// True when a DPAPI-protected token exists in settings.json but could
    /// not be decrypted on this machine / user (restored settings), so
    /// <see cref="LocalApiToken"/> is empty even though a token is stored.
    /// While set, nothing may auto-generate a replacement or persist the
    /// empty token over the stored ciphertext; only an explicit user
    /// regenerate / re-entry (which sets a non-empty token) clears it.
    /// Derived at load time; never persisted as its own option.
    /// </summary>
    public bool LocalApiTokenUndecryptable { get; set; }

    /// <summary>
    /// Comma/semicolon-separated browser origins allowed by CORS (e.g.
    /// <c>chrome-extension://&lt;id&gt;</c>). Empty = only loopback origins
    /// are echoed (never <c>*</c>); the bearer
    /// token is still required.
    /// </summary>
    public string LocalApiAllowedOrigins { get; set; } = string.Empty;

    /// <summary>
    /// Plugin UI language override.
    /// Empty or <c>system</c> = follow PowerToys / OS UI culture;
    /// <c>en</c> = English; <c>zh-CN</c> = 简体中文.
    /// Independent of <see cref="TargetLanguage"/>.
    /// </summary>
    public string UiLanguage { get; set; } = string.Empty;

    /// <summary>Model cache directory for Firefox NMT (empty = %LocalAppData%\firefoxnmt\models).</summary>
    public string FirefoxNmtModelDir { get; set; } = string.Empty;

    /// <summary>Source language for Firefox NMT (<c>auto</c> = auto-detect, or language code like <c>en</c>, <c>ja</c>).</summary>
    public string FirefoxNmtSourceLanguage { get; set; } = "auto";

    /// <summary>When true, Firefox NMT only uses locally cached models and never accesses the network.</summary>
    public bool FirefoxNmtOfflineMode { get; set; }

    /// <summary>Unload cached Firefox NMT ONNX sessions after this many idle minutes (0 = never, max 240).</summary>
    public int FirefoxNmtIdleUnloadMinutes { get; set; } = 10;

    /// <summary>
    /// When true, quietly query GitHub Releases for a newer tag than <c>plugin.json</c>.
    /// Default off; failures (private repo, network) are silent.
    /// </summary>
    public bool CheckForUpdates { get; set; }

    /// <summary>
    /// When true, scroll/stitch diagnostics go to the plugin debug log.
    /// Default off (quiet) — same intent as #54 not to spam.
    /// </summary>
    public bool VerboseScrollLogging { get; set; }

    /// <summary>Last used annotation stroke color in <c>#RRGGBB</c> format.</summary>
    public string LastStrokeColorHex { get; set; } = "#EE204D";

    /// <summary>Last used annotation stroke width in DIPs.</summary>
    public double LastStrokeWidth { get; set; } = 3.0;

    /// <summary>
    /// Recently picked custom annotation colors, comma-separated
    /// <c>#RRGGBB</c>, most recent first (see <c>Services.RecentColors</c>).
    /// Hidden option like <see cref="LastSelection"/>: written by the editor,
    /// excluded from the settings-window save patches so a stale draft
    /// cannot overwrite newer picks.
    /// </summary>
    public string RecentColors { get; set; } = string.Empty;

    /// <summary>Draw a rounded background behind text annotations. Default off.</summary>
    public bool TextBackgroundEnabled { get; set; }

    /// <summary>Text background color in <c>#RRGGBB</c> format.</summary>
    public string TextBackgroundColorHex { get; set; } = "#000000";

    /// <summary>Text background opacity, 0-100 percent.</summary>
    public int TextBackgroundOpacityPercent { get; set; } = 55;

    /// <summary>
    /// Beautify final exports (padding / rounded corners / shadow).
    /// Applies to confirm / copy / save (including auto-save), but not OCR,
    /// image translate or pinning. Screenshot history stores the
    /// un-beautified original so re-opening beautifies exactly once.
    /// Default off: exports stay pixel-exact until opted in.
    /// </summary>
    public bool BeautifyEnabled { get; set; }

    /// <summary>Beautify padding around the image, in output pixels (0-256).</summary>
    public int BeautifyPadding { get; set; } = 32;

    /// <summary>Beautify corner radius, in output pixels (0-64).</summary>
    public int BeautifyCornerRadius { get; set; } = 12;

    /// <summary>Beautify drop shadow under the image.</summary>
    public bool BeautifyShadow { get; set; } = true;

    /// <summary>Beautify drop shadow intensity (0-100 percent). Default 50.</summary>
    public int BeautifyShadowIntensity { get; set; } = 50;

    /// <summary>Beautify background preset (solid color/transparent or gradient).</summary>
    public BeautifyBackgroundPreset BeautifyBackgroundPreset { get; set; } = BeautifyBackgroundPreset.Solid;

    /// <summary>Beautify background color <c>#RRGGBB</c>; empty = transparent.</summary>
    public string BeautifyBackgroundColorHex { get; set; } = "#FFFFFF";

    /// <summary>
    /// Encoded last confirmed capture selection (physical pixels + monitor
    /// identity/bounds/DPI; see <c>Services.LastSelectionResolver</c>) for
    /// "repeat last selection". Hidden option: written by the capture flow
    /// itself, never shown in AdditionalOptions or the settings window, and
    /// excluded from the settings-window save patches so a stale draft cannot
    /// overwrite a newer capture. Empty = nothing to repeat yet.
    /// </summary>
    public string LastSelection { get; set; } = string.Empty;

    /// <summary>Formats a <see cref="Color"/> as <c>#RRGGBB</c>.</summary>
    public static string FormatColorHex(Color color)
        => string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    /// <summary>Parses a <c>#RRGGBB</c> string or returns <paramref name="fallback"/>.</summary>
    public static Color ParseColorHexOrDefault(string hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
        {
            span = span.Slice(1);
        }

        if (span.Length == 6
            && byte.TryParse(span.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return Color.FromRgb(r, g, b);
        }

        return fallback;
    }

    /// <summary>Fallback directory when <see cref="SaveDirectory"/> is not set.</summary>
    public static string DefaultSaveFolder
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Snip");

    /// <summary>Deep-enough copy for the settings editor draft.</summary>
    public SnipSettings Clone()
    {
        return new SnipSettings
        {
            SaveDirectory = SaveDirectory,
            CopyAfterCapture = CopyAfterCapture,
            NotifyOnCopy = NotifyOnCopy,
            AutoSaveAfterCapture = AutoSaveAfterCapture,
            FileNameTemplate = FileNameTemplate,
            JpegQuality = JpegQuality,
            DefaultSaveFormat = DefaultSaveFormat,
            OpenFolderAfterSave = OpenFolderAfterSave,
            GifFrameIntervalMs = GifFrameIntervalMs,
            GifMaxDimension = GifMaxDimension,
            GifMaxFrames = GifMaxFrames,
            HistoryEnabled = HistoryEnabled,
            HistoryRetentionDays = HistoryRetentionDays,
            CaptureDelayMs = CaptureDelayMs,
            ScrollIntervalMs = ScrollIntervalMs,
            ScrollMaxTiles = ScrollMaxTiles,
            GlobalHotkey = GlobalHotkey,
            FullScreenHotkey = FullScreenHotkey,
            WindowHotkey = WindowHotkey,
            HistoryHotkey = HistoryHotkey,
            ClipboardHotkey = ClipboardHotkey,
            RepeatSelectionHotkey = RepeatSelectionHotkey,
            OcrEngine = OcrEngine,
            OcrBackend = OcrBackend,
            PrewarmOcrOnCapture = PrewarmOcrOnCapture,
            TranslatorProvider = TranslatorProvider,
            TargetLanguage = TargetLanguage,
            TranslationCacheEnabled = TranslationCacheEnabled,
            PrewarmTranslatorOnTranslate = PrewarmTranslatorOnTranslate,
            LocalApiEnabled = LocalApiEnabled,
            LocalApiPort = LocalApiPort,
            LocalApiToken = LocalApiToken,
            LocalApiTokenUndecryptable = LocalApiTokenUndecryptable,
            LocalApiAllowedOrigins = LocalApiAllowedOrigins,
            UiLanguage = UiLanguage,
            FirefoxNmtModelDir = FirefoxNmtModelDir,
            FirefoxNmtSourceLanguage = FirefoxNmtSourceLanguage,
            FirefoxNmtOfflineMode = FirefoxNmtOfflineMode,
            FirefoxNmtIdleUnloadMinutes = FirefoxNmtIdleUnloadMinutes,
            CheckForUpdates = CheckForUpdates,
            VerboseScrollLogging = VerboseScrollLogging,
            LastStrokeColorHex = LastStrokeColorHex,
            LastStrokeWidth = LastStrokeWidth,
            RecentColors = RecentColors,
            TextBackgroundEnabled = TextBackgroundEnabled,
            TextBackgroundColorHex = TextBackgroundColorHex,
            TextBackgroundOpacityPercent = TextBackgroundOpacityPercent,
            BeautifyEnabled = BeautifyEnabled,
            BeautifyPadding = BeautifyPadding,
            BeautifyCornerRadius = BeautifyCornerRadius,
            BeautifyShadow = BeautifyShadow,
            BeautifyShadowIntensity = BeautifyShadowIntensity,
            BeautifyBackgroundPreset = BeautifyBackgroundPreset,
            BeautifyBackgroundColorHex = BeautifyBackgroundColorHex,
            LastSelection = LastSelection,
        };
    }

    /// <summary>
    /// Copies every user option from <paramref name="other"/> into this
    /// instance. The hidden editor-owned options
    /// (<see cref="RecentColors"/>, <see cref="LastSelection"/>) are
    /// deliberately excluded: this is the settings-window draft applying
    /// back into the live settings, and a draft snapshot from when the
    /// window opened must not roll back colors picked or a selection
    /// captured since. <see cref="Clone"/> copies them (it snapshots).
    /// </summary>
    public void CopyFrom(SnipSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        SaveDirectory = other.SaveDirectory;
        CopyAfterCapture = other.CopyAfterCapture;
        NotifyOnCopy = other.NotifyOnCopy;
        AutoSaveAfterCapture = other.AutoSaveAfterCapture;
        FileNameTemplate = other.FileNameTemplate;
        JpegQuality = other.JpegQuality;
        DefaultSaveFormat = other.DefaultSaveFormat;
        OpenFolderAfterSave = other.OpenFolderAfterSave;
        GifFrameIntervalMs = other.GifFrameIntervalMs;
        GifMaxDimension = other.GifMaxDimension;
        GifMaxFrames = other.GifMaxFrames;
        HistoryEnabled = other.HistoryEnabled;
        HistoryRetentionDays = other.HistoryRetentionDays;
        CaptureDelayMs = other.CaptureDelayMs;
        ScrollIntervalMs = other.ScrollIntervalMs;
        ScrollMaxTiles = other.ScrollMaxTiles;
        GlobalHotkey = other.GlobalHotkey;
        FullScreenHotkey = other.FullScreenHotkey;
        WindowHotkey = other.WindowHotkey;
        HistoryHotkey = other.HistoryHotkey;
        ClipboardHotkey = other.ClipboardHotkey;
        RepeatSelectionHotkey = other.RepeatSelectionHotkey;
        OcrEngine = other.OcrEngine;
        OcrBackend = other.OcrBackend;
        PrewarmOcrOnCapture = other.PrewarmOcrOnCapture;
        TranslatorProvider = other.TranslatorProvider;
        TargetLanguage = other.TargetLanguage;
        TranslationCacheEnabled = other.TranslationCacheEnabled;
        PrewarmTranslatorOnTranslate = other.PrewarmTranslatorOnTranslate;
        LocalApiEnabled = other.LocalApiEnabled;
        LocalApiPort = other.LocalApiPort;
        LocalApiToken = other.LocalApiToken;
        LocalApiTokenUndecryptable = other.LocalApiTokenUndecryptable;
        LocalApiAllowedOrigins = other.LocalApiAllowedOrigins;
        UiLanguage = other.UiLanguage;
        FirefoxNmtModelDir = other.FirefoxNmtModelDir;
        FirefoxNmtSourceLanguage = other.FirefoxNmtSourceLanguage;
        FirefoxNmtOfflineMode = other.FirefoxNmtOfflineMode;
        FirefoxNmtIdleUnloadMinutes = other.FirefoxNmtIdleUnloadMinutes;
        CheckForUpdates = other.CheckForUpdates;
        VerboseScrollLogging = other.VerboseScrollLogging;
        LastStrokeColorHex = other.LastStrokeColorHex;
        LastStrokeWidth = other.LastStrokeWidth;
        TextBackgroundEnabled = other.TextBackgroundEnabled;
        TextBackgroundColorHex = other.TextBackgroundColorHex;
        TextBackgroundOpacityPercent = other.TextBackgroundOpacityPercent;
        BeautifyEnabled = other.BeautifyEnabled;
        BeautifyPadding = other.BeautifyPadding;
        BeautifyCornerRadius = other.BeautifyCornerRadius;
        BeautifyShadow = other.BeautifyShadow;
        BeautifyShadowIntensity = other.BeautifyShadowIntensity;
        BeautifyBackgroundPreset = other.BeautifyBackgroundPreset;
        BeautifyBackgroundColorHex = other.BeautifyBackgroundColorHex;
    }
}
