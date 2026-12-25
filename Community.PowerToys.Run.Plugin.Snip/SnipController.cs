// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip;

/// <summary>
/// Runs a region screenshot on a single dedicated STA UI thread. PowerToys Run
/// invokes <see cref="Wox.Plugin.Result.Action"/> synchronously and hides its
/// window only after the action returns, so the capture is deferred: the thread
/// waits for the Run window to disappear, captures, then shows the editor.
/// </summary>
/// <remarks>
/// Heavy GDI capture and PNG encode run on the thread pool; WPF bitmaps,
/// overlay window, toolbar and clipboard stay on this one STA thread so
/// Freezable/DependencyObject affinity is preserved.
/// </remarks>
public static class SnipController
{
    private static readonly object Gate = new object();

    // Written on the snip STA (and cleared by ShutdownUiThread on the caller
    // thread), read from any thread in EnsureUiDispatcher: volatile so a
    // freshly started / shut down dispatcher is visible without taking Gate.
    private static volatile Dispatcher? _uiDispatcher;

    // Guarded by Gate. Tracks an in-flight STA bootstrap so a timed-out
    // EnsureUiDispatcher retries waiting on the same thread instead of
    // spawning a second STA whose dispatcher would race the first.
    private static bool _uiThreadStarted;
    private static ManualResetEventSlim? _uiDispatcherReady;

    /// <summary>
    /// WPF <see cref="System.Windows.Application"/> owned by the snip STA when we created it
    /// (only when <see cref="System.Windows.Application.Current"/> was null at STA start).
    /// Shutdown with <see cref="System.Windows.ShutdownMode.OnExplicitShutdown"/> so we do not
    /// tear down the PowerToys Run host Application.
    /// </summary>
    private static volatile System.Windows.Application? _snipApplication;

    private static volatile bool _ownsApplication;

    /// <summary>True while a snip editor overlay session is running (UI STA).</summary>
    private static volatile bool _sessionActive;

    // Last confirmed capture selection for "repeat last selection". Written on
    // the snip STA after a kept capture, seeded from persisted settings on
    // whichever thread loads them first; volatile for cross-thread visibility.
    private static volatile LastSelection? _lastSelection;

    // Created/closed on the host dispatcher (or snip STA headless fallback);
    // read on whichever dispatcher ShowTextTranslateWindowCore runs on.
    private static volatile TextTranslateWindow? _textTranslateWindow;

    // Created/closed on the host dispatcher (or snip STA headless
    // fallback); singleton like _textTranslateWindow so repeated
    // "snip history" triggers activate the open window instead of
    // stacking duplicates that each refresh/decrypt thumbnails.
    private static volatile ScreenshotHistoryWindow? _historyWindow;

    // Screenshot-history bookkeeping (Interlocked 0/1): whether the legacy
    // history-default migration has been given a chance to run this
    // process, and the last HistoryEnabled value a kept capture observed,
    // so an on->off transition invalidates recordings still queued.
    private static int _historyMigrationChecked;
    private static int _historyWasEnabled;

    /// <summary>
    /// Kicks off a screenshot. Returns immediately; <paramref name="notify"/> is
    /// invoked when the action finishes (success or failure).
    /// </summary>
    public static void Start(SnipSettings settings, Action<string, string> notify, CaptureKind kind = CaptureKind.Region)
        => StartCore(settings, notify, kind, repeatLastSelection: false);

    /// <summary>
    /// Region capture with the last confirmed selection pre-selected (same
    /// physical rect, resolved against the current monitors/DPI with safe
    /// degradation). With nothing to repeat yet, notifies and falls back to a
    /// plain region capture so the trigger is never dead. Returns immediately.
    /// </summary>
    public static void StartRepeatLastSelection(SnipSettings settings, Action<string, string> notify)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        SeedLastSelection(settings.LastSelection);
        if (_lastSelection == null)
        {
            try
            {
                notify(Properties.Resources.msg_no_last_selection, string.Empty);
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip repeat-selection notice failed: {ex.Message}", ex, typeof(SnipController));
            }

            StartCore(settings, notify, CaptureKind.Region, repeatLastSelection: false);
            return;
        }

        StartCore(settings, notify, CaptureKind.Region, repeatLastSelection: true);
    }

    /// <summary>
    /// Seeds the in-memory last selection from its persisted form (settings
    /// load). Never overwrites a newer in-memory value: the persisted copy
    /// can lag behind the capture that scheduled its write.
    /// </summary>
    public static void SeedLastSelection(string? encoded)
    {
        if (_lastSelection == null
            && LastSelectionResolver.TryDecode(encoded, out var decoded))
        {
            _lastSelection = decoded;
        }
    }

    private static void StartCore(
        SnipSettings settings,
        Action<string, string> notify,
        CaptureKind kind,
        bool repeatLastSelection)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);

        try
        {
            Dispatcher dispatcher = EnsureUiDispatcher();
            dispatcher.BeginInvoke(
                new Action(() => SafeFireAndForget.Run(
                    () => RunGuardedAsync(settings, notify, kind, repeatLastSelection),
                    "SnipController.RunGuardedAsync",
                    typeof(SnipController))),
                DispatcherPriority.Normal);
        }
        catch (Exception ex)
        {
            // STA bootstrap timeout / dispatcher shutting down must not bubble
            // into Result.Action or the global-hotkey callback in the host.
            Log.Exception($"Snip start failed: {ex.Message}", ex, typeof(SnipController));
            try
            {
                notify(Properties.Resources.msg_failed, ex.Message);
            }
            catch (Exception notifyEx)
            {
                Log.Exception($"Snip start failure notification failed: {notifyEx.Message}", notifyEx, typeof(SnipController));
            }
        }
    }

    /// <summary>
    /// Re-entry guard: while an editor overlay is already up, a second trigger
    /// (hotkey double-fire, PowerToys Run command) must NOT capture the screen
    /// again — the second capture would photograph the first overlay's dimmed
    /// preview and stack a second overlay on top, which reads as "the selection
    /// shows the whole screenshot window instead of the desktop".
    /// </summary>
    private static Task RunGuardedAsync(
        SnipSettings settings,
        Action<string, string> notify,
        CaptureKind kind,
        bool repeatLastSelection = false)
        => RunGuardedAsync(() => RunAsync(settings, notify, kind, repeatLastSelection));

    private static async Task RunGuardedAsync(Func<Task> session)
    {
        if (_sessionActive)
        {
            Log.Info("Snip session already active; ignoring duplicate trigger.", typeof(SnipController));
            return;
        }

        _sessionActive = true;
        try
        {
            await session().ConfigureAwait(true);
        }
        finally
        {
            _sessionActive = false;
        }
    }

    /// <summary>
    /// Opens the clipboard image in the same editor as a screenshot (annotate /
    /// OCR / translate / pin / copy / save). Returns immediately.
    /// </summary>
    public static void StartClipboardImageEdit(SnipSettings settings, Action<string, string> notify)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        StartImageEdit(settings, notify, () => RunClipboardImageEditAsync(settings, notify));
    }

    /// <summary>
    /// Opens an image file in the editor. A null/empty <paramref name="path"/>
    /// shows an Open File dialog first. Returns immediately.
    /// </summary>
    public static void StartImageFileEdit(SnipSettings settings, Action<string, string> notify, string? path)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        StartImageEdit(settings, notify, () => RunImageFileEditAsync(settings, notify, path));
    }

    /// <summary>
    /// Opens the first readable image from a dropped/copied file list,
    /// trying each supported file in order (a corrupt first file must not
    /// block a valid second one). Returns immediately.
    /// </summary>
    public static void StartImageFilesEdit(
        SnipSettings settings,
        Action<string, string> notify,
        System.Collections.Generic.IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentNullException.ThrowIfNull(paths);
        StartImageEdit(settings, notify, () => RunImageFilesEditAsync(settings, notify, paths));
    }

    private static async Task RunImageFilesEditAsync(
        SnipSettings settings,
        Action<string, string> notify,
        System.Collections.Generic.IReadOnlyList<string> paths)
    {
        try
        {
            ImageLoadError firstError = ImageLoadError.Unsupported;
            string? firstPath = null;
            foreach (string path in paths)
            {
                var (bitmap, error) = await Task.Run(() => ImageFileLoader.LoadFile(path)).ConfigureAwait(true);
                if (bitmap != null)
                {
                    await RunImageEditorAsync(bitmap, settings, notify, ImageEditOrigin.File).ConfigureAwait(true);
                    return;
                }

                if (firstPath == null)
                {
                    firstError = error;
                    firstPath = path;
                }
            }

            if (firstPath != null)
            {
                notify(ImageLoadErrorMessage(firstError), firstPath);
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip image files edit failed: {ex.Message}", ex, typeof(SnipController));
            notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    /// <summary>
    /// Reopens a screenshot-history entry in the editor. Returns immediately.
    /// </summary>
    public static void StartHistoryEntryEdit(SnipSettings settings, Action<string, string> notify, string entryId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        StartImageEdit(settings, notify, () => RunHistoryEntryEditAsync(settings, notify, entryId));
    }

    /// <summary>
    /// Opens a frozen pinned bitmap in the fullscreen editor (does not record
    /// into screenshot history because origin is <see cref="ImageEditOrigin.Pin"/>).
    /// Invokes <paramref name="onCompleted"/> after the editor session ends.
    /// </summary>
    public static void StartPinnedBitmapEdit(
        SnipSettings settings,
        Action<string, string> notify,
        System.Windows.Media.Imaging.BitmapSource frozenBitmap,
        Action? onCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentNullException.ThrowIfNull(frozenBitmap);

        StartImageEdit(settings, notify, async () =>
        {
            try
            {
                await RunImageEditorAsync(frozenBitmap, settings, notify, ImageEditOrigin.Pin).ConfigureAwait(true);
            }
            finally
            {
                onCompleted?.Invoke();
            }
        });
    }

    /// <summary>
    /// Shows the screenshot-history window on PowerToys Run's WPF dispatcher
    /// (same affinity rule as the settings window). Returns immediately.
    /// </summary>
    public static void ShowHistoryWindow(SnipSettings settings, Action<string, string> notify)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);

        try
        {
            var host = System.Windows.Application.Current?.Dispatcher;
            if (host != null)
            {
                host.BeginInvoke(
                    new Action(() => ShowHistoryWindowCore(settings, notify, setOwner: true)),
                    DispatcherPriority.Normal);
                return;
            }

            InvokeOnUiThread(() => ShowHistoryWindowCore(settings, notify, setOwner: false));
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history window dispatch failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static void ShowHistoryWindowCore(SnipSettings settings, Action<string, string> notify, bool setOwner)
    {
        try
        {
            UiLanguageHelper.Apply(settings.UiLanguage);

            var existing = _historyWindow;
            if (existing != null)
            {
                if (!existing.Dispatcher.CheckAccess())
                {
                    // Created on the other dispatcher (host vs headless STA
                    // fallback): re-check on its own dispatcher, where
                    // reading IsLoaded is legal.
                    existing.Dispatcher.BeginInvoke(
                        new Action(() => ActivateExistingHistoryWindow(existing, settings, notify)),
                        DispatcherPriority.Normal);
                    return;
                }

                if (existing.IsLoaded)
                {
                    ActivateExistingHistoryWindow(existing, settings, notify);
                    return;
                }

                // Stale reference (closed without clearing): replace below.
            }

            var window = new ScreenshotHistoryWindow(settings, notify);
            if (setOwner)
            {
                var main = System.Windows.Application.Current?.MainWindow;
                if (main != null && main.Dispatcher.CheckAccess() && main.IsVisible)
                {
                    window.Owner = main;
                }
            }

            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_historyWindow, window))
                {
                    _historyWindow = null;
                }
            };
            _historyWindow = window;
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history window failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    /// <summary>
    /// Activates the already-open history window. Must run on that
    /// window's dispatcher; refreshes its settings snapshot first.
    /// </summary>
    private static void ActivateExistingHistoryWindow(
        ScreenshotHistoryWindow window,
        SnipSettings settings,
        Action<string, string> notify)
    {
        try
        {
            if (!window.IsLoaded)
            {
                if (ReferenceEquals(_historyWindow, window))
                {
                    _historyWindow = null;
                }

                ShowHistoryWindow(settings, notify);
                return;
            }

            window.UpdateSettings(settings, notify);
            if (window.WindowState == System.Windows.WindowState.Minimized)
            {
                window.WindowState = System.Windows.WindowState.Normal;
            }

            window.Activate();
            window.Focus();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history window activate failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static async Task RunHistoryEntryEditAsync(SnipSettings settings, Action<string, string> notify, string entryId)
    {
        try
        {
            // Decrypt + decode off the STA; the frozen bitmap crosses back.
            var (bitmap, error) = await Task.Run(() =>
            {
                byte[]? png = ScreenshotHistoryStore.Default.GetImagePng(entryId);
                return png == null
                    ? ((System.Windows.Media.Imaging.BitmapSource?)null, ImageLoadError.Unreadable)
                    : ImageFileLoader.DecodeBytes(png);
            }).ConfigureAwait(true);
            if (bitmap == null)
            {
                notify(
                    error == ImageLoadError.Unreadable
                        ? Properties.Resources.msg_history_entry_unavailable
                        : ImageLoadErrorMessage(error),
                    string.Empty);
                return;
            }

            await RunImageEditorAsync(bitmap, settings, notify, ImageEditOrigin.History).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history entry edit failed: {ex.Message}", ex, typeof(SnipController));
            notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    private static void StartImageEdit(SnipSettings settings, Action<string, string> notify, Func<Task> session)
    {
        try
        {
            Dispatcher dispatcher = EnsureUiDispatcher();
            dispatcher.BeginInvoke(
                new Action(() => SafeFireAndForget.Run(
                    () => RunGuardedAsync(session),
                    "SnipController.RunGuardedAsync (image edit)",
                    typeof(SnipController))),
                DispatcherPriority.Normal);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip image edit start failed: {ex.Message}", ex, typeof(SnipController));
            try
            {
                notify(Properties.Resources.msg_failed, ex.Message);
            }
            catch (Exception notifyEx)
            {
                Log.Exception($"Snip image edit failure notification failed: {notifyEx.Message}", notifyEx, typeof(SnipController));
            }
        }
    }

    /// <summary>
    /// Opens the clipboard image in the editor. Only the clipboard
    /// <em>reads</em> run on this STA (the clipboard API requires it);
    /// every decode — PNG payload, raw DIB, copied file — runs on the
    /// thread pool, so a large clipboard image cannot freeze the STA
    /// (and with it the hotkey pump / overlay) while it decodes. The
    /// await continuations return to the STA for the next read / the
    /// editor. Preference order matches the old loader: PNG payload
    /// (lossless, keeps alpha), then the standard bitmap, then the
    /// first supported image in a copied file list.
    /// </summary>
    private static async Task RunClipboardImageEditAsync(SnipSettings settings, Action<string, string> notify)
    {
        try
        {
            var (bitmap, error, fromFile) = await LoadClipboardImageAsync().ConfigureAwait(true);
            if (bitmap == null)
            {
                notify(ImageLoadErrorMessage(error), string.Empty);
                return;
            }

            await RunImageEditorAsync(
                bitmap,
                settings,
                notify,
                fromFile ? ImageEditOrigin.File : ImageEditOrigin.Clipboard).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip clipboard image edit failed: {ex.Message}", ex, typeof(SnipController));
            notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    private static async Task<(System.Windows.Media.Imaging.BitmapSource? Bitmap, ImageLoadError Error, bool FromFile)>
        LoadClipboardImageAsync()
    {
        try
        {
            // 1) PNG payload: copy the bytes on the STA, decode off it.
            var pngRead = ReadClipboardStreamOnSta("PNG");
            if (pngRead.Error == ImageLoadError.TooLarge)
            {
                return (null, ImageLoadError.TooLarge, false);
            }

            if (pngRead.Bytes is { Length: > 0 } png
                && ImageFileLoader.DetectFormat(png) == DetectedImageFormat.Png)
            {
                var (bitmap, error) = await Task.Run(() => ImageFileLoader.DecodeBytes(png))
                    .ConfigureAwait(true);
                if (bitmap != null)
                {
                    return (bitmap, ImageLoadError.None, false);
                }

                if (error == ImageLoadError.TooLarge)
                {
                    return (null, error, false);
                }

                // Undecodable PNG payload: fall through to the bitmap.
            }

            // 2) Standard bitmap as raw CF_DIB bytes: wrap as BMP and
            // decode off the STA. The byte cap now applies here too —
            // the old GetImage() path materialized the bitmap before any
            // size was visible.
            var dibRead = ReadClipboardStreamOnSta(System.Windows.DataFormats.Dib);
            if (dibRead.Error == ImageLoadError.TooLarge)
            {
                return (null, ImageLoadError.TooLarge, false);
            }

            if (dibRead.Bytes is { Length: > 0 } dib)
            {
                var (bitmap, error) = await Task.Run(() =>
                {
                    byte[]? bmp = WrapClipboardDibAsBmp(dib);
                    return bmp == null
                        ? ((System.Windows.Media.Imaging.BitmapSource?)null, ImageLoadError.Unsupported)
                        : ImageFileLoader.DecodeBytes(bmp);
                }).ConfigureAwait(true);
                if (bitmap != null)
                {
                    return (bitmap, ImageLoadError.None, false);
                }

                if (error == ImageLoadError.TooLarge)
                {
                    return (null, error, false);
                }

                // Raw DIB unusable (exotic header): fall through to the
                // WPF bitmap read below, then to a copied file.
            }

            // 3) Fallback bitmap read for clipboards with no usable raw
            // payload (e.g. CF_BITMAP only). The read already returns a
            // frozen bitmap; hand it to the editor as-is — it makes the
            // single BGRA working copy there, so converting (and
            // re-freezing) a second full frame here was pure waste.
            var frozen = ReadClipboardBitmapOnSta(out var bitmapError);
            if (bitmapError == ImageLoadError.TooLarge)
            {
                return (null, ImageLoadError.TooLarge, false);
            }

            if (frozen != null)
            {
                return (frozen, ImageLoadError.None, false);
            }

            // 4) Copied file list: read the paths on the STA, decode off it,
            // trying each supported file in order.
            var files = ReadClipboardImageFilesOnSta();
            ImageLoadError firstError = ImageLoadError.Unsupported;
            bool anyFile = false;
            foreach (string file in files)
            {
                var (bitmap, error) = await Task.Run(() => ImageFileLoader.LoadFile(file))
                    .ConfigureAwait(true);
                if (bitmap != null)
                {
                    return (bitmap, ImageLoadError.None, true);
                }

                if (!anyFile)
                {
                    firstError = error;
                    anyFile = true;
                }
            }

            if (anyFile)
            {
                return (null, firstError, true);
            }

            return (null, ImageLoadError.NoClipboardImage, false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException
            or InvalidOperationException)
        {
            // Clipboard locked by another process or unavailable.
            Log.Warn($"Snip clipboard image load failed: {ex.Message}", typeof(SnipController));
            return (null, ImageLoadError.NoClipboardImage, false);
        }
    }

    /// <summary>
    /// Copies one clipboard stream format's bytes. STA only. A payload
    /// over the editor byte cap reports <see cref="ImageLoadError.TooLarge"/>
    /// without copying it into a second unbounded buffer.
    /// </summary>
    private static (byte[]? Bytes, ImageLoadError Error) ReadClipboardStreamOnSta(string format)
    {
        System.Windows.IDataObject? data = System.Windows.Clipboard.GetDataObject();
        if (data == null || !data.GetDataPresent(format))
        {
            return (null, ImageLoadError.None);
        }

        object? payload = data.GetData(format);
        return payload switch
        {
            byte[] bytes => ImageFileLoader.ValidateByteCount(bytes.Length) == ImageLoadError.TooLarge
                ? (null, ImageLoadError.TooLarge)
                : (bytes, ImageLoadError.None),
            Stream stream => ReadStreamCapped(stream, ImageFileLoader.MaxImageFileBytes),
            _ => (null, ImageLoadError.None),
        };
    }

    /// <summary>Reads a stream fully, refusing more than <paramref name="cap"/> bytes.</summary>
    internal static (byte[]? Bytes, ImageLoadError Error) ReadStreamCapped(Stream stream, long cap)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek)
        {
            if (stream.Length > cap)
            {
                return (null, ImageLoadError.TooLarge);
            }

            // Clipboard streams are not guaranteed to be rewound; the old
            // ToArray() read ignored Position, so do the same.
            stream.Position = 0;
        }

        using var copy = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (copy.Length + read > cap)
            {
                return (null, ImageLoadError.TooLarge);
            }

            copy.Write(buffer, 0, read);
        }

        return (copy.ToArray(), ImageLoadError.None);
    }

    /// <summary>
    /// WPF bitmap fallback read. STA only; returns a frozen bitmap (the
    /// editor's working copy is made from it on the editor STA) or null
    /// when the clipboard holds no bitmap. Over-cap dimensions report
    /// TooLarge.
    /// </summary>
    private static System.Windows.Media.Imaging.BitmapSource? ReadClipboardBitmapOnSta(
        out ImageLoadError error)
    {
        error = ImageLoadError.None;
        if (!System.Windows.Clipboard.ContainsImage())
        {
            return null;
        }

        var image = System.Windows.Clipboard.GetImage();
        if (image == null)
        {
            return null;
        }

        error = ImageFileLoader.ValidateDimensions(image.PixelWidth, image.PixelHeight);
        if (error != ImageLoadError.None)
        {
            return null;
        }

        if (!image.IsFrozen)
        {
            if (image.CanFreeze)
            {
                image.Freeze();
            }
            else
            {
                var clone = image.Clone();
                clone.Freeze();
                image = clone;
            }
        }

        return image;
    }

    /// <summary>Supported image paths in a copied file list, in order. STA only.</summary>
    private static System.Collections.Generic.List<string> ReadClipboardImageFilesOnSta()
    {
        var result = new System.Collections.Generic.List<string>();
        System.Windows.IDataObject? data = System.Windows.Clipboard.GetDataObject();
        if (data != null
            && data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            && data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            foreach (string file in files)
            {
                if (ImageFileLoader.IsSupportedExtension(file))
                {
                    result.Add(file);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Wraps raw CF_DIB bytes (BITMAPINFOHEADER / BITMAPCOREHEADER +
    /// optional color table/masks + pixels) in a BMP file header so the
    /// regular BMP decoder can read them off the STA. Returns null for a
    /// truncated or implausible header; the caller then falls back to
    /// the WPF bitmap read. Pure byte logic, unit-tested.
    /// </summary>
    internal static byte[]? WrapClipboardDibAsBmp(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 12)
        {
            return null;
        }

        uint headerSize = ReadUInt32(dib, 0);
        long pixelOffset;
        if (headerSize == 12)
        {
            // BITMAPCOREHEADER: u16 width/height/planes/bitCount, color
            // table entries are 3 bytes (RGBTRIPLE).
            int width = ReadUInt16(dib, 4);
            int height = ReadUInt16(dib, 6);
            int bitCount = ReadUInt16(dib, 10);
            if (width == 0 || height == 0)
            {
                return null;
            }

            long colors = bitCount <= 8 ? 1L << bitCount : 0;
            pixelOffset = 14 + headerSize + (colors * 3);
        }
        else if (headerSize >= 40)
        {
            if (dib.Length < 40)
            {
                return null;
            }

            int width = ReadInt32(dib, 4);
            int height = ReadInt32(dib, 8);
            int bitCount = ReadUInt16(dib, 14);
            uint compression = ReadUInt32(dib, 16);
            uint colorsUsed = ReadUInt32(dib, 32);
            if (width == 0 || height == 0 || bitCount == 0)
            {
                return null;
            }

            long colors = colorsUsed > 0
                ? colorsUsed
                : bitCount <= 8 ? 1L << bitCount : 0;

            // BI_BITFIELDS masks sit between a 40-byte header and the
            // color table; V4/V5 headers carry the masks inside.
            long masks = compression == 3 && headerSize == 40 ? 12 : 0;
            pixelOffset = 14 + headerSize + masks + (colors * 4);
        }
        else
        {
            return null;
        }

        if (pixelOffset < 14 + headerSize || pixelOffset > 14L + dib.Length)
        {
            return null;
        }

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        WriteUInt32(bmp, 2, (uint)bmp.Length);
        WriteUInt32(bmp, 10, (uint)pixelOffset);
        dib.CopyTo(bmp.AsSpan(14));
        return bmp;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset)
        => (ushort)(bytes[offset] | (bytes[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset)
        => (uint)(bytes[offset]
            | (bytes[offset + 1] << 8)
            | (bytes[offset + 2] << 16)
            | (bytes[offset + 3] << 24));

    private static int ReadInt32(ReadOnlySpan<byte> bytes, int offset)
        => unchecked((int)ReadUInt32(bytes, offset));

    private static void WriteUInt32(byte[] bytes, int offset, uint value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
        bytes[offset + 2] = (byte)(value >> 16);
        bytes[offset + 3] = (byte)(value >> 24);
    }

    private static async Task RunImageFileEditAsync(SnipSettings settings, Action<string, string> notify, string? path)
    {
        try
        {
            string? filePath = ImageFileLoader.NormalizePathArgument(path);
            if (filePath == null)
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = Properties.Resources.open_image_dialog_title,
                    Filter = Properties.Resources.open_image_dialog_filter,
                    CheckFileExists = true,
                    Multiselect = false,
                };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                filePath = dialog.FileName;
            }

            // Decode off the STA; the frozen result crosses back for editing.
            var (bitmap, error) = await Task.Run(() => ImageFileLoader.LoadFile(filePath)).ConfigureAwait(true);
            if (bitmap == null)
            {
                notify(ImageLoadErrorMessage(error), filePath);
                return;
            }

            await RunImageEditorAsync(bitmap, settings, notify, ImageEditOrigin.File).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip image file edit failed: {ex.Message}", ex, typeof(SnipController));
            notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    /// <summary>
    /// Shows an existing image (frozen bitmap from any thread) centered on the
    /// monitor under the cursor, in the same overlay editor as a capture.
    /// Must run on the snip STA.
    /// </summary>
    internal static async Task RunImageEditorAsync(
        System.Windows.Media.Imaging.BitmapSource frozenImage,
        SnipSettings settings,
        Action<string, string> notify,
        ImageEditOrigin origin)
    {
        var capture = CaptureFactory.Create();
        Core.ScreenInfo screen = Win32CaptureService.GetScreenAtCursor(capture.GetScreens());
        double dpi = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
        var (imageRect, pixelsPerDip) = ImageEditLayout.Compute(
            frozenImage.PixelWidth,
            frozenImage.PixelHeight,
            screen.Bounds.Width / dpi,
            screen.Bounds.Height / dpi,
            dpi);

        // Unfrozen working copy owned by this STA (magnifier/mosaic read it).
        var bitmap = ImageFileLoader.ToEditorBitmap(frozenImage);

        // History entries store the un-beautified original, so a reopened
        // entry beautifies normally on re-confirm (once, with the current
        // settings) exactly like a clipboard/file image — no exemption.
        await RunEditorAsync(
            bitmap,
            screen,
            [],
            settings,
            notify,
            initialSelection: imageRect,
            origin: origin,
            imageRect: imageRect,
            sourcePixelsPerDip: pixelsPerDip).ConfigureAwait(true);
    }

    internal static string ImageLoadErrorMessage(ImageLoadError error) => error switch
    {
        ImageLoadError.NoClipboardImage => Properties.Resources.msg_no_clipboard_image,
        ImageLoadError.Unsupported => Properties.Resources.msg_image_unsupported,
        ImageLoadError.TooLarge => Properties.Resources.msg_image_too_large,
        ImageLoadError.Unreadable => Properties.Resources.msg_image_unreadable,
        _ => Properties.Resources.msg_failed,
    };

    /// <summary>
    /// Creates the dedicated snip STA (dispatcher + DPI promotion + WPF Application)
    /// ahead of the first user trigger so the first Alt+A does not pay the thread
    /// bootstrap cost. Idempotent and safe to call from any thread; a concurrent
    /// <see cref="Start"/> simply wins the race and the loser reuses the winner.
    /// </summary>
    public static void PrewarmUiThread()
    {
        // Throws TimeoutException if the STA does not come up in time; the
        // caller (Main startup task) logs it. A later Start retries the wait.
        EnsureUiDispatcher();
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the dedicated STA UI dispatcher
    /// (same thread as the snip editor). Returns immediately.
    /// </summary>
    public static void InvokeOnUiThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureUiDispatcher().BeginInvoke(action, DispatcherPriority.Normal);
    }

    /// <summary>Bound for <see cref="InvokeOnUiThreadSync"/> (hotkey dispose).</summary>
    internal static readonly TimeSpan InvokeSyncTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Bound for the STA teardown dispatch in <see cref="ShutdownUiThread"/>.</summary>
    internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs <paramref name="action"/> synchronously on the dedicated STA UI dispatcher,
    /// bounded by <see cref="InvokeSyncTimeout"/>: a wedged STA (long modal
    /// loop, deadlock) must not hang the calling host thread forever —
    /// Dispose is the caller, and it already has a fallback for failure.
    /// Throws <see cref="TimeoutException"/> on timeout (the queued
    /// operation is aborted when it has not started yet) and rethrows the
    /// action's own exception unwrapped, like Dispatcher.Invoke did.
    /// </summary>
    public static void InvokeOnUiThreadSync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = EnsureUiDispatcher();
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        InvokeWithTimeout(dispatcher, action, DispatcherPriority.Normal, InvokeSyncTimeout, "InvokeOnUiThreadSync");
    }

    /// <summary>
    /// Dispatcher.Invoke with a bound. The operation is queued with
    /// InvokeAsync and waited on; on timeout it is aborted if it has not
    /// started (so it cannot run later against a newer STA generation's
    /// state), and a TimeoutException is thrown either way.
    /// </summary>
    private static void InvokeWithTimeout(
        Dispatcher dispatcher,
        Action action,
        DispatcherPriority priority,
        TimeSpan timeout,
        string operationName)
    {
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        var operation = dispatcher.InvokeAsync(action, priority);
        WaitForDispatcherOperation(operation.Task, timeout, operationName, () => operation.Abort());
    }

    /// <summary>
    /// Waits for a dispatched operation, unwrapping its exception and
    /// converting an overrun into a TimeoutException after invoking
    /// <paramref name="abort"/> (best-effort cancellation of a
    /// not-yet-started operation). Pure task logic, unit-tested.
    /// </summary>
    internal static void WaitForDispatcherOperation(
        Task operation,
        TimeSpan timeout,
        string operationName,
        Func<bool> abort)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(abort);
        bool completed = false;
        try
        {
            completed = operation.Wait(timeout);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            // Match Dispatcher.Invoke: surface the action's exception,
            // not the task wrapper.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(ex.InnerExceptions[0])
                .Throw();
        }

        if (!completed)
        {
            bool aborted;
            try
            {
                aborted = abort();
            }
            catch
            {
                aborted = false;
            }

            throw new TimeoutException(
                $"Snip STA operation '{operationName}' did not complete within {timeout.TotalSeconds:F0} seconds"
                + (aborted ? " (queued operation aborted)." : " (operation already running; not aborted)."));
        }
    }

    /// <summary>
    /// Shows the dedicated settings window on PowerToys Run's WPF dispatcher.
    /// When the user saves, <paramref name="onSaved"/> runs on that same dispatcher
    /// (hotkey re-registration still marshals to the snip STA via <see cref="InvokeOnUiThread"/>).
    /// </summary>
    /// <remarks>
    /// Settings must NOT use the dedicated snip capture STA. That thread owns overlay /
    /// clipboard Freezables; creating a settings <see cref="System.Windows.Window"/> there
    /// while Run's mouse/input runs on <c>Application.Current.Dispatcher</c> causes
    /// <see cref="System.InvalidOperationException"/> (Freezable/style seal) during mouse-over.
    /// Screenshot / editor flow stays on the dedicated STA via <see cref="Start"/>.
    /// </remarks>
    public static void ShowSettingsWindow(
        SnipSettings settings,
        Action<SnipSettings> onSaved,
        Func<SnipSettings>? currentSettings = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            // Prefer the host (PowerToys Run) dispatcher so styles/Freezables share affinity
            // with Run's mouse input. BeginInvoke so Result.Action can return and Run can hide.
            var host = System.Windows.Application.Current?.Dispatcher;
            if (host != null)
            {
                host.BeginInvoke(
                    new Action(() => ShowSettingsWindowCore(settings, onSaved, currentSettings, setOwner: true)),
                    DispatcherPriority.Normal);
                return;
            }

            // Unit tests / headless: no WPF Application — fall back to dedicated STA.
            InvokeOnUiThread(() => ShowSettingsWindowCore(settings, onSaved, currentSettings, setOwner: false));
        }
        catch (Exception ex)
        {
            // Dispatcher shutting down / STA bootstrap timeout: log instead of
            // bubbling into Result.Action in the host process.
            Log.Exception($"Snip settings window dispatch failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static void ShowSettingsWindowCore(
        SnipSettings settings,
        Action<SnipSettings> onSaved,
        Func<SnipSettings>? currentSettings,
        bool setOwner)
    {
        // Construction, ShowDialog and the save callback all run inside a
        // dispatcher callback: an escape here would be an unhandled Dispatcher
        // exception in the host, so the whole sequence is guarded. The
        // window reports every Apply/Save through onApplied with the fresh
        // settings instance, so no post-dialog callback is needed.
        try
        {
            UiLanguageHelper.Apply(settings.UiLanguage);
            var window = new SnipSettingsWindow(
                settings,
                onApplied: applied => onSaved?.Invoke(applied),
                currentSettings: currentSettings);
            if (setOwner)
            {
                // Only set Owner on the same thread as MainWindow (never cross-dispatcher).
                var main = System.Windows.Application.Current?.MainWindow;
                if (main != null && main.Dispatcher.CheckAccess())
                {
                    window.Owner = main;
                }
            }

            _ = window.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings window failed: {ex.Message}", ex, typeof(SnipController));
            return;
        }
    }

    /// <summary>
    /// Opens (or activates) the standalone text translation window on the host
    /// dispatcher (or snip STA if headless).
    /// </summary>
    public static void ShowTextTranslateWindow(SnipSettings settings, string? initialText = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var host = System.Windows.Application.Current?.Dispatcher;
            if (host != null)
            {
                host.BeginInvoke(
                    new Action(() => ShowTextTranslateWindowCore(settings, initialText, setOwner: true)),
                    DispatcherPriority.Normal);
                return;
            }

            InvokeOnUiThread(() => ShowTextTranslateWindowCore(settings, initialText, setOwner: false));
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip text translate window dispatch failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static void ShowTextTranslateWindowCore(SnipSettings settings, string? initialText, bool setOwner)
    {
        try
        {
            UiLanguageHelper.Apply(settings.UiLanguage);

            var existing = _textTranslateWindow;
            if (existing != null)
            {
                if (!existing.Dispatcher.CheckAccess())
                {
                    // The window was created on the other dispatcher (host vs
                    // headless STA fallback). Even reading IsLoaded here would
                    // throw VerifyAccess, so re-check on its own dispatcher.
                    existing.Dispatcher.BeginInvoke(
                        new Action(() => ActivateExistingTextTranslateWindow(existing, settings, initialText)),
                        DispatcherPriority.Normal);
                    return;
                }

                if (existing.IsLoaded)
                {
                    ActivateExistingTextTranslateWindow(existing, settings, initialText);
                    return;
                }

                // Stale reference to a window that never loaded / already
                // closed without clearing the field: fall through and replace it.
            }

            var window = new TextTranslateWindow(settings, initialText);
            if (setOwner)
            {
                var main = System.Windows.Application.Current?.MainWindow;
                if (main != null && main.Dispatcher.CheckAccess() && main.IsVisible)
                {
                    window.Owner = main;
                }
            }

            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_textTranslateWindow, window))
                {
                    _textTranslateWindow = null;
                }
            };
            _textTranslateWindow = window;
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            // A window assigned above but never loaded is replaced on the next
            // call (the IsLoaded check), so no stale-state cleanup is needed.
            Log.Exception($"Snip text translate window failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    /// <summary>
    /// Activates an already-created text translation window. Must run on that
    /// window's dispatcher; refreshes its settings snapshot so a reused window
    /// does not keep translating with the settings from its first opening.
    /// </summary>
    private static void ActivateExistingTextTranslateWindow(
        TextTranslateWindow window,
        SnipSettings settings,
        string? initialText)
    {
        try
        {
            if (!window.IsLoaded)
            {
                if (ReferenceEquals(_textTranslateWindow, window))
                {
                    _textTranslateWindow = null;
                }

                ShowTextTranslateWindow(settings, initialText);
                return;
            }

            window.UpdateSettings(settings);
            if (window.WindowState == System.Windows.WindowState.Minimized)
            {
                window.WindowState = System.Windows.WindowState.Normal;
            }

            window.Activate();
            if (!string.IsNullOrWhiteSpace(initialText))
            {
                window.SetSourceAndTranslate(initialText);
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip text translate window activate failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static Dispatcher EnsureUiDispatcher()
    {
        var existing = _uiDispatcher;
        if (existing != null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
        {
            return existing;
        }

        ManualResetEventSlim ready;
        lock (Gate)
        {
            existing = _uiDispatcher;
            if (existing != null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
            {
                return existing;
            }

            if (existing != null)
            {
                // Shutdown in progress but ShutdownUiThread / the STA exit
                // path has not cleared the fields yet: retire this generation
                // so a fresh STA can start. The old thread's exit cleanup is
                // identity-guarded and will not clobber the new generation.
                _uiDispatcher = null;
                _uiThreadStarted = false;
                _uiDispatcherReady = null;
            }

            if (!_uiThreadStarted)
            {
                _uiThreadStarted = true;

                // Intentionally never disposed: a caller that times out (or a
                // retry) may still wait on this event, and disposing it would
                // make the STA thread's Set() / a waiter's Wait() throw
                // ObjectDisposedException. One small event per STA generation.
                ready = new ManualResetEventSlim(false);
                _uiDispatcherReady = ready;
                StartUiThread(ready);
            }
            else
            {
                ready = _uiDispatcherReady!;
            }
        }

        // Wait outside Gate so ShutdownUiThread and other Ensure callers are
        // not blocked behind this bootstrap, and bound the wait: a wedged STA
        // bootstrap must not hang the host thread (Result.Action / Init)
        // forever. On timeout the thread keeps starting in the background and
        // the next call waits on the same event instead of spawning a rival STA.
        if (!ready.Wait(TimeSpan.FromSeconds(10)))
        {
            var timeout = new TimeoutException("Snip UI thread did not become ready within 10 seconds.");
            Log.Exception($"Snip STA bootstrap timed out: {timeout.Message}", timeout, typeof(SnipController));
            throw timeout;
        }

        // Re-check after the wait: the dispatcher is published before
        // ready.Set(), so a ShutdownUiThread racing the bootstrap can
        // have started (or finished) shutdown while we waited. Returning
        // it would hand callers a dispatcher whose BeginInvoke throws —
        // or worse, silently drops work — instead of failing fast here
        // where every caller already handles bootstrap failure.
        var dispatcher = _uiDispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            throw new InvalidOperationException("Snip UI dispatcher shut down during startup.");
        }

        return dispatcher;
    }

    private static void StartUiThread(ManualResetEventSlim ready)
    {
        var thread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                // The PowerToys Run host process may be DPI-unaware; every
                // GetMonitorInfo/GetDpiForMonitor/cursor coordinate this plugin
                // reads would then come back virtualized (e.g. 2752x1152 instead
                // of the physical 3440x1440) while the WPF window still renders
                // at the real monitor DPI — stretching the overlay preview,
                // selection and dim mask off the actual screen content. Promote
                // before any window/coordinate work: process-wide when possible
                // (host windows already exist, so this usually fails), else on
                // this STA thread only, which still fixes every call the snip
                // UI thread itself makes.
                try
                {
                    if (!Core.Win32.SetProcessDpiAwarenessContext(Core.Win32.PerMonitorAwareV2))
                    {
                        IntPtr prev = Core.Win32.SetThreadDpiAwarenessContext(Core.Win32.PerMonitorAwareV2);
                        if (prev == new IntPtr(-1))
                        {
                            Log.Warn("Snip STA: thread DPI promotion to PMv2 failed; coordinates may stay virtualized.", typeof(SnipController));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"Snip STA: DPI awareness promotion threw: {ex.Message}", typeof(SnipController));
                }

                // Dispatcher.CurrentDispatcher creates this thread's dispatcher.
                dispatcher = Dispatcher.CurrentDispatcher;
                _uiDispatcher = dispatcher;

                // ThemeManager.OnSystemThemeChanged (PowerToys host) calls
                // Application.Current.Windows. System theme broadcasts also hit WPF
                // windows / message-only HwndSource on this dedicated STA. Without an
                // Application created on this thread, Application.Current stays the
                // host instance (other thread) → VerifyAccess → unhandled
                // InvalidOperationException kills PowerToys.PowerLauncher.
                // Create a dedicated Application with OnExplicitShutdown when none
                // exists yet (tests / headless). WPF allows only one Application per
                // AppDomain, so when the host already owns Current we cannot create a
                // second — install a Dispatcher unhandled-exception filter for that
                // known ThemeManager affinity failure instead. GlobalHotkeyService /
                // SnipWindow are created later via BeginInvoke after ready.Set().
                TryCreateSnipApplicationOrFilter(dispatcher);
            }
            catch (Exception ex)
            {
                // Never let bootstrap failure escape this thread unhandled, and
                // always release waiters (finally) so they fail fast instead of
                // only via the 10-second timeout.
                Log.Exception($"Snip STA bootstrap failed: {ex.Message}", ex, typeof(SnipController));
            }
            finally
            {
                ready.Set();
            }

            if (dispatcher == null)
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_uiDispatcherReady, ready))
                    {
                        _uiDispatcherReady = null;
                        _uiThreadStarted = false;
                    }
                }

                return;
            }

            Dispatcher.Run();

            // Dispatcher.Run returned (explicit shutdown). Drop our Application
            // reference; do not touch the host Application. Identity guards: a
            // newer STA generation may already have replaced these fields.
            bool wasCurrentGeneration;
            lock (Gate)
            {
                wasCurrentGeneration = ReferenceEquals(_uiDispatcher, dispatcher);
                if (wasCurrentGeneration)
                {
                    _uiDispatcher = null;
                }

                if (ReferenceEquals(_uiDispatcherReady, ready))
                {
                    _uiDispatcherReady = null;
                    _uiThreadStarted = false;
                }
            }

            if (wasCurrentGeneration)
            {
                _snipApplication = null;
                _ownsApplication = false;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "Snip-UI";
        thread.Start();
    }

    /// <summary>
    /// Shuts down the dedicated snip STA (owned Application if any, then dispatcher)
    /// without calling <see cref="System.Windows.Application.Shutdown"/> on the host.
    /// Call after disposing <c>GlobalHotkeyService</c> on this same STA.
    /// </summary>
    public static void ShutdownUiThread()
    {
        Dispatcher? dispatcher;
        lock (Gate)
        {
            dispatcher = _uiDispatcher;
        }

        if (dispatcher == null)
        {
            return;
        }

        try
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            // Tear down on the STA itself so Application/Dispatcher
            // affinity holds, bounded so a wedged STA cannot hang Dispose
            // forever. On timeout the finally below still retires this
            // generation, so a later Init can start a fresh STA; the old
            // background thread is abandoned, not joined.
            InvokeWithTimeout(
                dispatcher,
                () =>
                {
                    if (_ownsApplication && _snipApplication != null)
                    {
                        try
                        {
                            // OnExplicitShutdown: only this call ends our Application;
                            // host Application.Current (if any) is untouched.
                            _snipApplication.Shutdown();
                        }
                        catch (Exception ex)
                        {
                            Log.Exception($"Snip Application.Shutdown failed: {ex.Message}", ex, typeof(SnipController));
                            Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                        }
                        finally
                        {
                            _snipApplication = null;
                            _ownsApplication = false;
                        }
                    }
                    else
                    {
                        Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    }
                },
                DispatcherPriority.Send,
                ShutdownTimeout,
                "ShutdownUiThread");
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip STA shutdown failed: {ex.Message}", ex, typeof(SnipController));
        }
        finally
        {
            lock (Gate)
            {
                if (ReferenceEquals(_uiDispatcher, dispatcher))
                {
                    _uiDispatcher = null;
                    _uiDispatcherReady = null;
                    _uiThreadStarted = false;
                }
            }
        }
    }

    private static void TryCreateSnipApplicationOrFilter(Dispatcher dispatcher)
    {
        try
        {
            if (System.Windows.Application.Current == null)
            {
                _snipApplication = new System.Windows.Application
                {
                    ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown,
                };
                _ownsApplication = true;
                Log.Info("Snip STA created dedicated WPF Application (OnExplicitShutdown).", typeof(SnipController));
            }
            else
            {
                // Host (PowerToys Run) already owns Application.Current — a second
                // Application per AppDomain is forbidden. Filter the ThemeManager
                // cross-thread FATAL so the dedicated-STA editor can stay as-is.
                Log.Info(
                    "Snip STA: host Application.Current present; installing ThemeManager affinity exception filter.",
                    typeof(SnipController));
            }
        }
        catch (InvalidOperationException ex)
        {
            // new Application() when one already exists.
            _snipApplication = null;
            _ownsApplication = false;
            Log.Warn($"Snip STA could not create Application: {ex.Message}", typeof(SnipController));
        }

        // Production path: host owns Application — keep editor on this STA and swallow
        // the known ThemeManager → Application.Windows VerifyAccess FATAL only.
        if (!_ownsApplication)
        {
            InstallThemeAffinityExceptionFilter(dispatcher);
        }
    }

    private static void InstallThemeAffinityExceptionFilter(Dispatcher dispatcher)
    {
        dispatcher.UnhandledException -= OnSnipDispatcherUnhandledException;
        dispatcher.UnhandledException += OnSnipDispatcherUnhandledException;
    }

    private static void OnSnipDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (!IsThemeManagerCrossThreadAccess(e.Exception))
        {
            return;
        }

        Log.Warn(
            $"Snip STA handled ThemeManager/Application.Windows cross-thread access (process kept alive): {e.Exception.Message}",
            typeof(SnipController));
        e.Handled = true;
    }

    /// <summary>
    /// Matches InvalidOperationException from ThemeManager.OnSystemThemeChanged →
    /// Application.get_Windows → VerifyAccess when the callback runs on this STA.
    /// </summary>
    private static bool IsThemeManagerCrossThreadAccess(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is not InvalidOperationException)
            {
                continue;
            }

            string st = cur.StackTrace ?? string.Empty;
            if (st.Contains("ThemeManager", StringComparison.Ordinal)
                || st.Contains("get_Windows", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task RunAsync(
        SnipSettings settings,
        Action<string, string> notify,
        CaptureKind kind,
        bool repeatLastSelection = false)
    {
        System.Windows.Media.Imaging.WriteableBitmap? bitmap = null;
        try
        {
            // Give PowerToys Run time to hide its window before the capture.
            // Visible topmost countdown when delay > 0 (same STA as the editor).
            if (settings.CaptureDelayMs > 0)
            {
                await CaptureCountdownWindow.RunAsync(settings.CaptureDelayMs).ConfigureAwait(true);
            }

            var capture = CaptureFactory.Create();
            var screens = capture.GetScreens();
            System.Windows.Rect? initialSelection = null;
            Core.ScreenInfo screen;
            System.Collections.Generic.IReadOnlyList<Core.ScreenInfo> monitors = Win32CaptureService.PhysicalScreens(screens);

            if (kind == CaptureKind.ActiveWindow)
            {
                if (!Win32CaptureService.TryGetForegroundWindowBounds(out var phys))
                {
                    notify(Properties.Resources.msg_failed, Properties.Resources.msg_no_active_window);
                    return;
                }

                var host = Win32CaptureService.GetScreenAtPhysicalPoint(
                    screens,
                    new System.Windows.Point(phys.X + (phys.Width / 2.0), phys.Y + (phys.Height / 2.0)));
                double dpi = host.DpiScale > 0 ? host.DpiScale : 1.0;
                screen = new Core.ScreenInfo(
                    IntPtr.Zero,
                    "ActiveWindow",
                    new System.Windows.Rect(phys.X, phys.Y, phys.Width, phys.Height),
                    new System.Windows.Rect(phys.X, phys.Y, phys.Width, phys.Height),
                    dpi,
                    false);

                // Prefer WinRT CreateForWindow (HDR / cursor); GDI BitBlt of the window rect otherwise.
                IntPtr hwnd = Core.Win32.GetForegroundWindow();
                using (var frame = await Task.Run(() =>
                {
                    if (Core.WinRtGraphicsCapture.TryCaptureWindow(hwnd, captureCursor: true, out var winrt)
                        && winrt != null)
                    {
                        return winrt;
                    }

                    return capture.CaptureScreenRectPixels(phys.X, phys.Y, phys.Width, phys.Height);
                }).ConfigureAwait(true))
                {
                    bitmap = frame.ToWriteableBitmap();
                }

                initialSelection = new System.Windows.Rect(0, 0, phys.Width / dpi, phys.Height / dpi);
                monitors = [];
            }
            else
            {
                // One monitor: that monitor (unchanged). Several: whole virtual desktop so the
                // selection may span monitors (physical pixels; overlay maps DIP via its window DPI).
                screen = Win32CaptureService.ChooseCaptureTarget(screens);

                // GDI BitBlt off the UI STA (owned DIB, no mid-frame byte[]); Span-copy to WB on STA.
                using (var frame = await Task.Run(() => capture.CaptureScreenPixels(screen)).ConfigureAwait(true))
                {
                    bitmap = frame.ToWriteableBitmap();
                }

                if (kind == CaptureKind.FullScreen)
                {
                    double dpi = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
                    initialSelection = new System.Windows.Rect(0, 0, screen.Bounds.Width / dpi, screen.Bounds.Height / dpi);
                }
                else if (repeatLastSelection)
                {
                    // Resolve against the live layout: same monitor reuses the
                    // physical rect (DPI-only changes included), a resized
                    // monitor scales proportionally, a removed monitor clamps
                    // into the desktop. Unavailable = plain region capture.
                    var resolved = LastSelectionResolver.Resolve(
                        _lastSelection,
                        monitors,
                        out var resolution);
                    if (resolved.HasValue)
                    {
                        double dpi = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
                        var rect = resolved.Value;
                        initialSelection = new System.Windows.Rect(
                            (rect.X - screen.Bounds.X) / dpi,
                            (rect.Y - screen.Bounds.Y) / dpi,
                            rect.Width / dpi,
                            rect.Height / dpi);
                        Log.Info(
                            $"Snip repeat last selection: {resolution} -> {rect.Width}x{rect.Height} at {rect.X},{rect.Y}.",
                            typeof(SnipController));
                    }
                    else
                    {
                        Log.Info(
                            "Snip repeat last selection unavailable on current layout; plain region capture.",
                            typeof(SnipController));
                    }
                }
            }

            await RunEditorAsync(
                bitmap,
                screen,
                monitors,
                settings,
                notify,
                initialSelection,
                captureKind: kind).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip capture failed: {ex.Message}", ex, typeof(SnipController));
            notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    private static async Task RunEditorAsync(
        System.Windows.Media.Imaging.WriteableBitmap bitmap,
        Core.ScreenInfo screen,
        System.Collections.Generic.IReadOnlyList<Core.ScreenInfo> monitors,
        SnipSettings? settings,
        Action<string, string> notify,
        System.Windows.Rect? initialSelection = null,
        ImageEditOrigin origin = ImageEditOrigin.Capture,
        CaptureKind captureKind = CaptureKind.Region,
        System.Windows.Rect? imageRect = null,
        double sourcePixelsPerDip = 0)
    {
        var defaultStroke = SnipSettings.ParseColorHexOrDefault(
            settings?.LastStrokeColorHex ?? string.Empty,
            System.Windows.Media.Color.FromRgb(238, 32, 77));
        double defaultWidth = settings is { LastStrokeWidth: > 0 } ? settings.LastStrokeWidth : 3.0;
        bool isImageEdit = imageRect is { Width: > 0, Height: > 0 };
        var request = new EditRequest
        {
            InitialSelection = initialSelection,
            DefaultStroke = defaultStroke,
            DefaultStrokeWidth = defaultWidth,

            // Scroll capture and GIF recording photograph the desktop behind
            // the overlay; they are meaningless for an existing image.
            EnableScrollCapture = !isImageEdit,
            EnableGifRecording = !isImageEdit,
            ImageRect = isImageEdit ? imageRect : null,
            SourcePixelsPerDip = sourcePixelsPerDip,
            RecentColors = RecentColors.Parse(settings?.RecentColors),
            TextBackgroundEnabled = settings?.TextBackgroundEnabled ?? false,
            TextBackgroundColor = SnipSettings.ParseColorHexOrDefault(
                settings?.TextBackgroundColorHex ?? string.Empty,
                System.Windows.Media.Colors.Black),
            TextBackgroundOpacityPercent = Math.Clamp(settings?.TextBackgroundOpacityPercent ?? 55, 0, 100),
        };
        var window = new SnipWindow(bitmap, screen, request, settings, monitors);
        window.ShowDialog();

        // OCR / translate / pin are opened as session children inside SnipWindow
        // (overlay hide → result → restore). Only finishing outcomes reach here.
        var result = window.Result;
        if (result == null || result.Outcome == EditOutcome.Cancelled || result.PngBytes == null)
        {
            return;
        }

        // Confirm / copy / save are the moments the user kept the image; those
        // (and only those) enter the screenshot history, and only for fresh
        // captures — clipboard images, opened files and reopened history
        // entries are not recorded (RecordHistory enforces the origin).
        // Cancel, OCR/translate peeks, pin-only sessions and GIF recordings
        // do not.
        if (result.Outcome is EditOutcome.Confirmed or EditOutcome.Copied or EditOutcome.Saved)
        {
            RecordHistory(settings, result, origin);
            if (ShouldRememberLastSelection(origin, captureKind))
            {
                RememberLastSelection(window);
            }
        }

        if (result.Outcome == EditOutcome.Copied)
        {
            // The editor already copied to the clipboard.
            return;
        }

        if (result.Outcome == EditOutcome.Saved)
        {
            if (settings!.CopyAfterCapture)
            {
                await TryCopyAsync(result.Result, result.PngBytes).ConfigureAwait(true);
            }

            notify(Properties.Resources.msg_saved, result.SavedPath ?? string.Empty);
            ScreenshotFileSaver.MaybeOpenFolderAfterSave(settings, result.SavedPath);
            return;
        }

        // Confirmed: apply the user's clipboard / auto-save preferences.
        bool copyFailed = false;
        if (settings!.CopyAfterCapture)
        {
            copyFailed = !await TryCopyAsync(result.Result, result.PngBytes).ConfigureAwait(true);
        }

        if (settings.AutoSaveAfterCapture)
        {
            // Encode in the configured default format (PNG keeps the
            // already-encoded bytes; other formats encode the result
            // bitmap, falling back to PNG bytes if it is unavailable).
            byte[] saveBytes = result.PngBytes;
            string saveExtension = ".png";
            if (settings.DefaultSaveFormat != ImageFileFormat.Png && result.Result != null)
            {
                try
                {
                    // Thread-pool encode: this runs on the capture STA
                    // after ShowDialog, and a large TIFF/GIF/WebP encode
                    // must not freeze it.
                    saveBytes = await PngEncoder.EncodeAsync(
                        result.Result,
                        settings.DefaultSaveFormat,
                        settings.JpegQuality).ConfigureAwait(true);
                    saveExtension = PngEncoder.ExtensionFor(settings.DefaultSaveFormat);
                }
                catch (Exception ex)
                {
                    // Codec unavailable/failure: fall back to the PNG
                    // bytes already encoded instead of losing the
                    // auto-save entirely. The saved path in the
                    // notification carries the .png extension, so the
                    // substitution is visible, not silent.
                    Log.Exception(
                        $"Snip auto-save encode failed, saving PNG instead: {ex.Message}",
                        ex,
                        typeof(SnipController));
                    saveBytes = result.PngBytes;
                    saveExtension = ".png";
                }
            }

            var (ok, path, error) = await ScreenshotFileSaver.SaveAsync(
                saveBytes,
                settings.SaveDirectory,
                SnipSettings.DefaultSaveFolder,
                settings.FileNameTemplate,
                result.Result?.PixelWidth ?? 0,
                result.Result?.PixelHeight ?? 0,
                saveExtension).ConfigureAwait(true);
            if (ok)
            {
                notify(Properties.Resources.msg_saved, path ?? string.Empty);
                ScreenshotFileSaver.MaybeOpenFolderAfterSave(settings, path);
                return;
            }

            notify(Properties.Resources.msg_failed, error ?? string.Empty);
            return;
        }

        if (copyFailed)
        {
            notify(Properties.Resources.ocr_copy_failed, string.Empty);
        }
        else if (settings.CopyAfterCapture && settings.NotifyOnCopy)
        {
            notify(Properties.Resources.msg_copied, string.Empty);
        }
    }

    /// <summary>
    /// Stores a kept capture's selection for "repeat last selection", in
    /// memory and (debounced) in the hidden LastSelection settings option so
    /// it survives a restart. Cancelled/image-edit sessions never reach here.
    /// </summary>
    /// <summary>
    /// Only a kept <em>region</em> capture updates "repeat last
    /// selection". Full-screen / active-window captures also produce a
    /// selection rect (the whole monitor / window), and remembering it
    /// would silently replace the user's region with that — the next
    /// repeat would pre-select the full screen instead of their region.
    /// Image edits (clipboard / file / history) never count either.
    /// </summary>
    internal static bool ShouldRememberLastSelection(ImageEditOrigin origin, CaptureKind kind)
        => origin == ImageEditOrigin.Capture && kind == CaptureKind.Region;

    private static void RememberLastSelection(SnipWindow window)
    {
        var info = window.PhysicalSelectionInfo;
        if (info == null)
        {
            return;
        }

        _lastSelection = info;
        SnipSettingsPersister.SchedulePersist(
        [
            SnipSettingsPersister.OptionPatch.Text(
                "LastSelection",
                LastSelectionResolver.Encode(info)),
        ]);
    }

    /// <summary>
    /// Picks the PNG screenshot history stores: the un-beautified original
    /// when beautification was applied to the export, otherwise the export
    /// PNG itself (already the original). Dimensions come from the
    /// original's PNG header in the first case — the export bitmap's
    /// dimensions include beautification padding and must not be recorded
    /// for the original — and from the export bitmap in the second.
    /// Returns <c>false</c> when the original's header cannot be parsed
    /// (fail-closed: record nothing rather than the beautified image).
    /// </summary>
    internal static bool TryResolveHistoryImage(
        byte[]? unbeautifiedPngBytes,
        byte[] exportPngBytes,
        int exportPixelWidth,
        int exportPixelHeight,
        out byte[] historyPngBytes,
        out int pixelWidth,
        out int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(exportPngBytes);
        if (unbeautifiedPngBytes is { Length: > 0 })
        {
            historyPngBytes = unbeautifiedPngBytes;
            if (ImageFileLoader.TryParseHeaderDimensions(
                    unbeautifiedPngBytes,
                    out long headerWidth,
                    out long headerHeight)
                && headerWidth <= int.MaxValue
                && headerHeight <= int.MaxValue)
            {
                pixelWidth = (int)headerWidth;
                pixelHeight = (int)headerHeight;
                return true;
            }

            pixelWidth = 0;
            pixelHeight = 0;
            return false;
        }

        historyPngBytes = exportPngBytes;
        pixelWidth = exportPixelWidth;
        pixelHeight = exportPixelHeight;
        return true;
    }

    /// <summary>
    /// Best-effort history recording off the STA: thumbnail + DPAPI encryption
    /// + file IO must never delay or fail the capture outcome. The PNG bytes
    /// are already encoded by the editor; the thumbnail is derived from them
    /// on the thread pool. History stores the un-beautified original
    /// (<see cref="EditResult.UnbeautifiedPngBytes"/> when beautification
    /// was applied to the export), never the beautified output, so
    /// reopening an entry beautifies it once instead of stacking frames.
    /// </summary>
    /// <remarks>
    /// Only fresh captures are recorded (clipboard / file / history-reopen
    /// edits never are), and only when the user opted in. The store
    /// generation is snapshot synchronously here, at confirm time, so a
    /// clear/disable landing while the recording is queued makes the queued
    /// task discard itself instead of writing the image back. The legacy
    /// history-default migration also runs on this path (once per process
    /// even when history is off, so its marker exists before any later
    /// explicit opt-in; on every recording while on, so a stale in-memory
    /// legacy <c>true</c> cannot keep recording).
    /// </remarks>
    private static void RecordHistory(SnipSettings? settings, EditResult result, ImageEditOrigin origin)
    {
        if (settings == null
            || !ScreenshotHistoryStore.IsRecordableOrigin(origin)
            || result.PngBytes == null || result.PngBytes.Length == 0
            || result.Result == null)
        {
            return;
        }

        if (!settings.HistoryEnabled)
        {
            if (Interlocked.Exchange(ref _historyWasEnabled, 0) == 1)
            {
                // Just turned off: recordings queued while it was on must
                // not write after the opt-out.
                ScreenshotHistoryStore.Default.InvalidatePendingAdds();
            }

            if (Interlocked.Exchange(ref _historyMigrationChecked, 1) == 0)
            {
                SafeFireAndForget.Run(
                    () => Task.Run(() =>
                    {
                        try
                        {
                            bool enabled = SnipSettingsPersister.MigrateLegacyHistoryDefault(
                                settings,
                                () => ScreenshotHistoryStore.Default.Count > 0);
                            Interlocked.Exchange(ref _historyWasEnabled, enabled ? 1 : 0);
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"Snip history default migration failed: {ex.Message}", typeof(SnipController));
                        }
                    }),
                    "SnipController.RecordHistory (migration)",
                    typeof(SnipController));
            }

            return;
        }

        Interlocked.Exchange(ref _historyWasEnabled, 1);
        if (!TryResolveHistoryImage(
                result.UnbeautifiedPngBytes,
                result.PngBytes,
                result.Result.PixelWidth,
                result.Result.PixelHeight,
                out byte[] png,
                out int width,
                out int height))
        {
            // The un-beautified original's header did not parse: skip
            // recording rather than store the beautified export (or the
            // original under the beautified dimensions).
            Log.Warn(
                "Snip history recording skipped: un-beautified original could not be measured.",
                typeof(SnipController));
            return;
        }

        // Without beautification the result bitmap IS the recorded image:
        // shrink it to a frozen thumbnail here on the owning STA instead of
        // decoding the full-size PNG (plus its editor-bitmap copy) on the
        // thread pool just to produce a 320px thumbnail. With beautification
        // the recorded original exists only as PNG bytes, so that path
        // keeps the background decode. Any failure falls back to decoding.
        System.Windows.Media.Imaging.BitmapSource? thumbnailBitmap = null;
        if (result.UnbeautifiedPngBytes == null
            && ScreenshotHistoryStore.IsWithinPixelLimits(width, height))
        {
            try
            {
                thumbnailBitmap = BitmapPreview.CreateThumbnail(result.Result);
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip history thumbnail pre-shrink failed, will decode instead: {ex.Message}", typeof(SnipController));
            }
        }

        long generation = ScreenshotHistoryStore.Default.SnapshotGeneration();
        SafeFireAndForget.Run(
            () => Task.Run(() =>
            {
                try
                {
                    Interlocked.Exchange(ref _historyMigrationChecked, 1);
                    if (!SnipSettingsPersister.MigrateLegacyHistoryDefault(
                            settings,
                            () => ScreenshotHistoryStore.Default.Count > 0))
                    {
                        Interlocked.Exchange(ref _historyWasEnabled, 0);
                        return;
                    }

                    // Same pixel caps as the reopen path: an over-limit
                    // capture (e.g. a >100 MP scrolling stitch) could never
                    // be reopened from history, so it is not recorded
                    // instead of becoming an unopenable entry. Checking
                    // before decode also skips decoding it just to fail.
                    if (!ScreenshotHistoryStore.IsWithinPixelLimits(width, height))
                    {
                        Log.Info(
                            $"Snip history recording skipped: {width}x{height} exceeds the reopen pixel caps.",
                            typeof(SnipController));
                        return;
                    }

                    byte[] thumbnail;
                    if (thumbnailBitmap != null)
                    {
                        thumbnail = BitmapPreview.EncodeThumbnailPng(thumbnailBitmap);
                    }
                    else
                    {
                        var (decoded, _) = ImageFileLoader.DecodeBytes(png);
                        if (decoded == null)
                        {
                            Log.Warn(
                                "Snip history recording skipped: capture could not be decoded for its thumbnail.",
                                typeof(SnipController));
                            return;
                        }

                        thumbnail = BitmapPreview.EncodeThumbnailPng(decoded);
                    }

                    if (thumbnail.Length == 0)
                    {
                        Log.Warn(
                            "Snip history recording skipped: thumbnail encoding produced no image.",
                            typeof(SnipController));
                        return;
                    }

                    ScreenshotHistoryStore.Default.Add(
                        png,
                        thumbnail,
                        width,
                        height,
                        origin,
                        expectedGeneration: generation,
                        retentionDays: settings.HistoryRetentionDays);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Snip history recording failed: {ex.Message}", typeof(SnipController));
                }
            }),
            "SnipController.RecordHistory",
            typeof(SnipController));
    }

    /// <summary>Large frames: CopyPixels/DIB build off the UI thread via <see cref="ClipboardService.CopyBitmapAsync"/>.</summary>
    private static async Task<bool> TryCopyAsync(System.Windows.Media.Imaging.BitmapSource? bitmap, byte[]? pngBytes = null)
    {
        if (bitmap == null)
        {
            return false;
        }

        try
        {
            return await ClipboardService.CopyBitmapAsync(bitmap, pngBytes).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip clipboard copy failed: {ex.Message}", ex, typeof(SnipController));
            return false;
        }
    }
}
