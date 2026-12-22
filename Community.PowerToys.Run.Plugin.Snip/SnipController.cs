// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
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
            var window = new ScreenshotHistoryWindow(settings, notify);
            if (setOwner)
            {
                var main = System.Windows.Application.Current?.MainWindow;
                if (main != null && main.Dispatcher.CheckAccess() && main.IsVisible)
                {
                    window.Owner = main;
                }
            }

            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history window failed: {ex.Message}", ex, typeof(SnipController));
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
                    ? ((System.Windows.Media.Imaging.WriteableBitmap?)null, ImageLoadError.Unreadable)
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

    private static async Task RunClipboardImageEditAsync(SnipSettings settings, Action<string, string> notify)
    {
        try
        {
            // Clipboard access must stay on this STA thread.
            var (bitmap, error, fromFile) = ImageFileLoader.LoadClipboard();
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

    /// <summary>
    /// Runs <paramref name="action"/> synchronously on the dedicated STA UI dispatcher.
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

        dispatcher.Invoke(action, DispatcherPriority.Normal);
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
    public static void ShowSettingsWindow(SnipSettings settings, Action onSaved)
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
                    new Action(() => ShowSettingsWindowCore(settings, onSaved, setOwner: true)),
                    DispatcherPriority.Normal);
                return;
            }

            // Unit tests / headless: no WPF Application — fall back to dedicated STA.
            InvokeOnUiThread(() => ShowSettingsWindowCore(settings, onSaved, setOwner: false));
        }
        catch (Exception ex)
        {
            // Dispatcher shutting down / STA bootstrap timeout: log instead of
            // bubbling into Result.Action in the host process.
            Log.Exception($"Snip settings window dispatch failed: {ex.Message}", ex, typeof(SnipController));
        }
    }

    private static void ShowSettingsWindowCore(SnipSettings settings, Action onSaved, bool setOwner)
    {
        // Construction, ShowDialog and the save callback all run inside a
        // dispatcher callback: an escape here would be an unhandled Dispatcher
        // exception in the host, so the whole sequence is guarded.
        bool saved;
        try
        {
            UiLanguageHelper.Apply(settings.UiLanguage);
            var window = new SnipSettingsWindow(settings);
            if (setOwner)
            {
                // Only set Owner on the same thread as MainWindow (never cross-dispatcher).
                var main = System.Windows.Application.Current?.MainWindow;
                if (main != null && main.Dispatcher.CheckAccess())
                {
                    window.Owner = main;
                }
            }

            saved = window.ShowDialog() == true;
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings window failed: {ex.Message}", ex, typeof(SnipController));
            return;
        }

        if (saved)
        {
            try
            {
                onSaved?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip settings onSaved failed: {ex.Message}", ex, typeof(SnipController));
            }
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

        return _uiDispatcher
            ?? throw new InvalidOperationException("Snip UI dispatcher shut down during startup.");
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

            // Tear down on the STA itself so Application/Dispatcher affinity holds.
            dispatcher.Invoke(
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
                DispatcherPriority.Send);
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

            await RunEditorAsync(bitmap, screen, monitors, settings, notify, initialSelection).ConfigureAwait(true);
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
        SnipSettings settings,
        Action<string, string> notify,
        System.Windows.Rect? initialSelection = null,
        ImageEditOrigin origin = ImageEditOrigin.Capture,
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
        // (and only those) enter the screenshot history. Cancel, OCR/translate
        // peeks, pin-only sessions and GIF recordings do not.
        if (result.Outcome is EditOutcome.Confirmed or EditOutcome.Copied or EditOutcome.Saved)
        {
            RecordHistory(settings, result, origin);
            if (origin == ImageEditOrigin.Capture)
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
            return;
        }

        // Confirmed: apply the user's clipboard / auto-save preferences.
        if (settings!.CopyAfterCapture)
        {
            await TryCopyAsync(result.Result, result.PngBytes).ConfigureAwait(true);
        }

        if (settings.AutoSaveAfterCapture)
        {
            var (ok, path, error) = await ScreenshotFileSaver.SavePngAsync(
                result.PngBytes,
                settings.SaveDirectory,
                SnipSettings.DefaultSaveFolder,
                settings.FileNameTemplate,
                result.Result?.PixelWidth ?? 0,
                result.Result?.PixelHeight ?? 0).ConfigureAwait(true);
            if (ok)
            {
                notify(Properties.Resources.msg_saved, path ?? string.Empty);
                return;
            }

            notify(Properties.Resources.msg_failed, error ?? string.Empty);
            return;
        }

        if (settings.CopyAfterCapture && settings.NotifyOnCopy)
        {
            notify(Properties.Resources.msg_copied, string.Empty);
        }
    }

    /// <summary>
    /// Stores a kept capture's selection for "repeat last selection", in
    /// memory and (debounced) in the hidden LastSelection settings option so
    /// it survives a restart. Cancelled/image-edit sessions never reach here.
    /// </summary>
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
    /// Best-effort history recording off the STA: thumbnail + DPAPI encryption
    /// + file IO must never delay or fail the capture outcome. The PNG bytes
    /// are already encoded by the editor; the thumbnail is derived from them
    /// on the thread pool.
    /// </summary>
    private static void RecordHistory(SnipSettings settings, EditResult result, ImageEditOrigin origin)
    {
        if (settings == null || !settings.HistoryEnabled
            || result.PngBytes == null || result.PngBytes.Length == 0
            || result.Result == null)
        {
            return;
        }

        byte[] png = result.PngBytes;
        int width = result.Result.PixelWidth;
        int height = result.Result.PixelHeight;
        SafeFireAndForget.Run(
            () => Task.Run(() =>
            {
                try
                {
                    var (decoded, _) = ImageFileLoader.DecodeBytes(png);
                    byte[] thumbnail = decoded == null
                        ? []
                        : BitmapPreview.EncodeThumbnailPng(decoded);
                    ScreenshotHistoryStore.Default.Add(png, thumbnail, width, height, origin);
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
    private static async Task TryCopyAsync(System.Windows.Media.Imaging.BitmapSource? bitmap, byte[]? pngBytes = null)
    {
        if (bitmap == null)
        {
            return;
        }

        try
        {
            await ClipboardService.CopyBitmapAsync(bitmap, pngBytes).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip clipboard copy failed: {ex.Message}", ex, typeof(SnipController));
        }
    }
}
