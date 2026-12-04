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
    private static Dispatcher? _uiDispatcher;

    /// <summary>
    /// WPF <see cref="System.Windows.Application"/> owned by the snip STA when we created it
    /// (only when <see cref="System.Windows.Application.Current"/> was null at STA start).
    /// Shutdown with <see cref="System.Windows.ShutdownMode.OnExplicitShutdown"/> so we do not
    /// tear down the PowerToys Run host Application.
    /// </summary>
    private static System.Windows.Application? _snipApplication;

    private static bool _ownsApplication;

    /// <summary>True while a snip editor overlay session is running (UI STA).</summary>
    private static bool _sessionActive;
    private static TextTranslateWindow? _textTranslateWindow;

    /// <summary>
    /// Kicks off a screenshot. Returns immediately; <paramref name="notify"/> is
    /// invoked when the action finishes (success or failure).
    /// </summary>
    public static void Start(SnipSettings settings, Action<string, string> notify, CaptureKind kind = CaptureKind.Region)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Dispatcher dispatcher = EnsureUiDispatcher();
        dispatcher.BeginInvoke(new Action(() => _ = RunGuardedAsync(settings, notify, kind)), DispatcherPriority.Normal);
    }

    /// <summary>
    /// Re-entry guard: while an editor overlay is already up, a second trigger
    /// (hotkey double-fire, PowerToys Run command) must NOT capture the screen
    /// again — the second capture would photograph the first overlay's dimmed
    /// preview and stack a second overlay on top, which reads as "the selection
    /// shows the whole screenshot window instead of the desktop".
    /// </summary>
    private static async Task RunGuardedAsync(SnipSettings settings, Action<string, string> notify, CaptureKind kind)
    {
        if (_sessionActive)
        {
            Log.Info("Snip session already active; ignoring duplicate trigger.", typeof(SnipController));
            return;
        }

        _sessionActive = true;
        try
        {
            await RunAsync(settings, notify, kind).ConfigureAwait(true);
        }
        finally
        {
            _sessionActive = false;
        }
    }

    /// <summary>
    /// Creates the dedicated snip STA (dispatcher + DPI promotion + WPF Application)
    /// ahead of the first user trigger so the first Alt+A does not pay the thread
    /// bootstrap cost. Idempotent and safe to call from any thread; a concurrent
    /// <see cref="Start"/> simply wins the race and the loser reuses the winner.
    /// </summary>
    public static void PrewarmUiThread()
    {
        _ = EnsureUiDispatcher();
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

    private static void ShowSettingsWindowCore(SnipSettings settings, Action onSaved, bool setOwner)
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

        var ok = window.ShowDialog() == true;
        if (ok)
        {
            onSaved?.Invoke();
        }
    }

    /// <summary>
    /// Opens (or activates) the standalone text translation window on the host
    /// dispatcher (or snip STA if headless).
    /// </summary>
    public static void ShowTextTranslateWindow(SnipSettings settings, string? initialText = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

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

    private static void ShowTextTranslateWindowCore(SnipSettings settings, string? initialText, bool setOwner)
    {
        UiLanguageHelper.Apply(settings.UiLanguage);
        if (_textTranslateWindow != null && _textTranslateWindow.IsLoaded)
        {
            if (_textTranslateWindow.WindowState == System.Windows.WindowState.Minimized)
            {
                _textTranslateWindow.WindowState = System.Windows.WindowState.Normal;
            }

            _textTranslateWindow.Activate();
            if (!string.IsNullOrWhiteSpace(initialText))
            {
                _textTranslateWindow.SetSourceAndTranslate(initialText);
            }

            return;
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

    private static Dispatcher EnsureUiDispatcher()
    {
        if (_uiDispatcher != null)
        {
            return _uiDispatcher;
        }

        lock (Gate)
        {
            if (_uiDispatcher != null)
            {
                return _uiDispatcher;
            }

            using var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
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
                _uiDispatcher = Dispatcher.CurrentDispatcher;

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
                TryCreateSnipApplicationOrFilter(_uiDispatcher);

                ready.Set();
                Dispatcher.Run();

                // Dispatcher.Run returned (explicit shutdown). Drop our Application
                // reference; do not touch the host Application.
                _snipApplication = null;
                _ownsApplication = false;
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Name = "Snip-UI";
            thread.Start();
            ready.Wait();
            return _uiDispatcher!;
        }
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

    private static async Task RunAsync(SnipSettings settings, Action<string, string> notify, CaptureKind kind)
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
        System.Windows.Rect? initialSelection = null)
    {
        var defaultStroke = SnipSettings.ParseColorHexOrDefault(
            settings?.LastStrokeColorHex ?? string.Empty,
            System.Windows.Media.Color.FromRgb(238, 32, 77));
        double defaultWidth = settings is { LastStrokeWidth: > 0 } ? settings.LastStrokeWidth : 3.0;
        var request = new EditRequest
        {
            InitialSelection = initialSelection,
            DefaultStroke = defaultStroke,
            DefaultStrokeWidth = defaultWidth,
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
                SnipSettings.DefaultSaveFolder).ConfigureAwait(true);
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
