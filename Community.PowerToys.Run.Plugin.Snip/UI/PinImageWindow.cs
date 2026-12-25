// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Lightweight Snipaste-style pin: topmost thin-border window showing a still
/// screenshot at full original bitmap resolution. Drag to move; mouse wheel zooms;
/// Ctrl+wheel changes opacity; Ctrl+C copies; Ctrl+S saves; Ctrl+0 resets 1:1;
/// Ctrl+T toggles mouse click-through; Esc, double-click, or context menu closes it.
/// </summary>
public sealed class PinImageWindow : Window
{
    internal const double MinZoom = 0.10;
    internal const double MaxZoom = 8.0;
    internal const double MinOpacity = 0.15;
    internal const double MaxOpacity = 1.0;
    internal const double CrispPixelZoomThreshold = 2.0;
    private const double ZoomStep = 1.1;
    private const double OpacityStep = 0.05;

    private static readonly SolidColorBrush NormalBorderBrush = CreateFrozenBrush(76, 194, 255);
    private static readonly SolidColorBrush ClickThroughBorderBrush = CreateFrozenBrush(245, 158, 11);

    // Total-pixel budget across all live pins (full-resolution bitmaps stay
    // resident): registering a pin over budget closes the oldest pins.
    private static readonly PinPixelBudget PixelBudget = new();
    private static readonly Dictionary<long, PinImageWindow> LivePins = new();
    private static readonly object LivePinsLock = new();
    private static long _nextPinId;
    private static Window? _restoreAllPill;
    private static TextBlock? _restoreAllPillText;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly long _pinId = Interlocked.Increment(ref _nextPinId);
    private readonly BitmapSource _bitmap;
    private readonly SnipSettings? _settings;
    private readonly Image _imageView;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly MenuItem _clickThroughMenuItem;
    private readonly MenuItem _hideOthersMenuItem;
    private readonly MenuItem _restoreAllMenuItem;
    private Point _dragStart;
    private bool _dragging;
    private double _zoom = 1.0;
    private bool _isClickThrough;
    private bool _hiddenByBatch;
    private long _baseExStyle;
    private bool _baseExStyleCaptured;
    private Window? _clickThroughBadge;
    private Window? _statusBadge;
    private Border? _statusBadgeBorder;
    private TextBlock? _statusBadgeText;
    private System.Windows.Threading.DispatcherTimer? _statusBadgeTimer;

    public PinImageWindow(BitmapSource image, SnipSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        _settings = settings;

        Title = Properties.Resources.pin_window_title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = true;
        Background = new SolidColorBrush(Color.FromRgb(32, 32, 36));
        BorderBrush = NormalBorderBrush;
        BorderThickness = new Thickness(1);
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Cursor = Cursors.SizeAll;
        Opacity = 1.0;

        // Keep full original bitmap resolution in an independent frozen WriteableBitmap
        // while scaling initial window DIP dimensions to fit the screen work area.
        _bitmap = BitmapPreview.ForPin(image);
        _zoom = BitmapPreview.ComputeInitialPinZoom(
            _bitmap.PixelWidth,
            _bitmap.PixelHeight,
            _bitmap.DpiX,
            _bitmap.DpiY,
            SystemParameters.WorkArea.Width,
            SystemParameters.WorkArea.Height,
            MinZoom);
        _scale.ScaleX = _zoom;
        _scale.ScaleY = _zoom;

        _imageView = new Image
        {
            Source = _bitmap,
            Stretch = Stretch.None,
            SnapsToDevicePixels = true,
            LayoutTransform = _scale,
        };
        RenderOptions.SetBitmapScalingMode(_imageView, SelectScalingMode(_zoom));

        Content = _imageView;

        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = Properties.Resources.pin_menu_copy };
        copyItem.Click += (sender, e) => SafeFireAndForget.Run(() => CopyImageAsync(), "PinImageWindow.CopyImageAsync", typeof(PinImageWindow));
        menu.Items.Add(copyItem);

        var saveItem = new MenuItem { Header = Properties.Resources.pin_menu_save };
        saveItem.Click += (sender, e) => SafeFireAndForget.Run(() => SaveImageAsync(), "PinImageWindow.SaveImageAsync", typeof(PinImageWindow));
        menu.Items.Add(saveItem);

        var ocrItem = new MenuItem { Header = Properties.Resources.pin_menu_ocr };
        ocrItem.Click += (sender, e) => OpenOcrWindow();
        menu.Items.Add(ocrItem);

        var translateItem = new MenuItem { Header = Properties.Resources.pin_menu_translate };
        translateItem.Click += (sender, e) => OpenTranslateWindow();
        menu.Items.Add(translateItem);

        var editItem = new MenuItem { Header = Properties.Resources.pin_menu_edit };
        editItem.Click += (sender, e) => OpenInEditor();
        menu.Items.Add(editItem);

        menu.Items.Add(new Separator());

        var opacityMenu = new MenuItem { Header = Properties.Resources.pin_menu_opacity };
        foreach (int pct in new[] { 100, 80, 60, 40, 20 })
        {
            var presetItem = new MenuItem { Header = $"{pct}%" };
            double targetOpacity = pct / 100.0;
            presetItem.Click += (sender, e) => SetOpacityWithBadge(targetOpacity);
            opacityMenu.Items.Add(presetItem);
        }

        menu.Items.Add(opacityMenu);

        var resetItem = new MenuItem { Header = Properties.Resources.pin_menu_reset_zoom };
        resetItem.Click += (sender, e) => ResetZoomAndOpacity();
        menu.Items.Add(resetItem);

        _clickThroughMenuItem = new MenuItem
        {
            Header = Properties.Resources.pin_menu_click_through,
            IsCheckable = true,
        };
        _clickThroughMenuItem.Click += (sender, e) => SetClickThrough(!_isClickThrough);
        menu.Items.Add(_clickThroughMenuItem);

        menu.Items.Add(new Separator());

        _hideOthersMenuItem = new MenuItem { Header = Properties.Resources.pin_menu_hide_others };
        _hideOthersMenuItem.Click += (sender, e) => HideOtherPins(this);
        menu.Items.Add(_hideOthersMenuItem);

        var hideAllItem = new MenuItem { Header = Properties.Resources.pin_menu_hide_all };
        hideAllItem.Click += (sender, e) => HideAllPins();
        menu.Items.Add(hideAllItem);

        _restoreAllMenuItem = new MenuItem { Header = Properties.Resources.pin_menu_restore_all };
        _restoreAllMenuItem.Click += (sender, e) => RestoreAllHiddenPins();
        menu.Items.Add(_restoreAllMenuItem);

        menu.Opened += (sender, e) =>
        {
            int liveCount = LivePinCount;
            int hiddenCount = HiddenPinCount;
            _hideOthersMenuItem.IsEnabled = liveCount > 1;
            _restoreAllMenuItem.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            _restoreAllMenuItem.Header = Properties.Resources.pin_menu_restore_all.Replace(
                "{0}",
                hiddenCount.ToString(System.Globalization.CultureInfo.CurrentCulture),
                StringComparison.Ordinal);
        };

        menu.Items.Add(new Separator());

        var closeItem = new MenuItem { Header = Properties.Resources.pin_menu_close };
        closeItem.Click += (sender, e) => Close();
        menu.Items.Add(closeItem);

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = Properties.Resources.pin_hint_wheel,
            IsEnabled = false,
        });
        ContextMenu = menu;

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseWheel += OnPreviewMouseWheel;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        MouseMove += OnMouseMove;
        LocationChanged += (sender, e) => RepositionClickThroughBadge();
        SizeChanged += (sender, e) => RepositionClickThroughBadge();
        LocationChanged += (sender, e) => RepositionStatusBadge();
        SizeChanged += (sender, e) => RepositionStatusBadge();
        Closed += (sender, e) =>
        {
            UnregisterPin();
            _statusBadgeTimer?.Stop();
            CloseClickThroughBadge();
            CloseStatusBadge();
        };
        MouseDoubleClick += (sender, e) =>
        {
            Close();
            e.Handled = true;
        };

        Loaded += (sender, e) => PlaceNearCursor();

        RegisterPin();
    }

    /// <summary>
    /// Registers this pin against the shared total-pixel budget and closes
    /// any oldest pins evicted to fit it (on their own dispatchers, deferred
    /// so construction of this window finishes first).
    /// </summary>
    private void RegisterPin()
    {
        long pixels = (long)_bitmap.PixelWidth * _bitmap.PixelHeight;
        IReadOnlyList<long> evicted;
        lock (LivePinsLock)
        {
            LivePins[_pinId] = this;
            evicted = PixelBudget.Register(_pinId, pixels);
        }

        CloseEvictedPins(evicted);
    }

    private static void CloseEvictedPins(IReadOnlyList<long> evicted)
    {
        foreach (long evictedId in evicted)
        {
            PinImageWindow? victim;
            lock (LivePinsLock)
            {
                // The victim stays in LivePins until its Closed handler
                // unregisters it: removing it here first meant a failed
                // Close left a live window that the budget no longer
                // accounted for and no later eviction could ever reach.
                LivePins.TryGetValue(evictedId, out victim);
            }

            if (victim == null)
            {
                continue;
            }

            Log.Info(
                $"Snip pin budget ({PinPixelBudget.DefaultMaxTotalPixels} px) exceeded; closing oldest pin.",
                typeof(PinImageWindow));
            try
            {
                victim.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        victim.Close();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Snip pin eviction close failed: {ex.Message}", typeof(PinImageWindow));
                        ReRegisterPin(victim);
                    }
                }));
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip pin eviction close failed: {ex.Message}", typeof(PinImageWindow));
                ReRegisterPin(victim);
            }
        }
    }

    /// <summary>
    /// An evicted pin whose Close failed is still live and still holds
    /// its bitmap: put it back on the budget (as newest, so the next
    /// eviction takes a different pin first) instead of leaving it
    /// unaccounted. Any pins that evicts are closed in turn.
    /// </summary>
    private static void ReRegisterPin(PinImageWindow pin)
    {
        IReadOnlyList<long> evicted;
        lock (LivePinsLock)
        {
            if (!LivePins.ContainsKey(pin._pinId))
            {
                return; // Closed meanwhile; nothing to account for.
            }

            long pixels = (long)pin._bitmap.PixelWidth * pin._bitmap.PixelHeight;
            evicted = PixelBudget.Register(pin._pinId, pixels);
        }

        CloseEvictedPins(evicted);
    }

    private void UnregisterPin()
    {
        int remainingHidden;
        lock (LivePinsLock)
        {
            LivePins.Remove(_pinId);
            PixelBudget.Unregister(_pinId);
            remainingHidden = LivePins.Values.Count(p => p._hiddenByBatch);
        }

        if (remainingHidden == 0)
        {
            CloseRestoreAllPill();
        }
    }

    internal static int LivePinCount
    {
        get
        {
            lock (LivePinsLock)
            {
                return LivePins.Count;
            }
        }
    }

    internal static int HiddenPinCount
    {
        get
        {
            lock (LivePinsLock)
            {
                return LivePins.Values.Count(p => p._hiddenByBatch);
            }
        }
    }

    /// <summary>Hides every live pin window and optionally shows a floating restore pill.</summary>
    public static int HideAllPins(bool showRestorePill = true)
    {
        List<PinImageWindow> snapshot;
        lock (LivePinsLock)
        {
            snapshot = LivePins.Values.ToList();
        }

        int hidden = 0;
        foreach (var pin in snapshot)
        {
            if (pin.HideForBatch())
            {
                hidden++;
            }
        }

        int totalHidden = HiddenPinCount;
        if (showRestorePill && totalHidden > 0)
        {
            ShowOrUpdateRestoreAllPill(totalHidden);
        }

        return hidden;
    }

    /// <summary>Hides all other live pins while keeping <paramref name="keep"/> visible.</summary>
    public static int HideOtherPins(PinImageWindow keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        List<PinImageWindow> snapshot;
        lock (LivePinsLock)
        {
            snapshot = LivePins.Values.Where(p => !ReferenceEquals(p, keep)).ToList();
        }

        int hidden = 0;
        foreach (var pin in snapshot)
        {
            if (pin.HideForBatch())
            {
                hidden++;
            }
        }

        return hidden;
    }

    /// <summary>Restores every pin window hidden via batch hide and closes the restore pill.</summary>
    public static int RestoreAllHiddenPins()
    {
        List<PinImageWindow> snapshot;
        lock (LivePinsLock)
        {
            snapshot = LivePins.Values.Where(p => p._hiddenByBatch).ToList();
        }

        int restored = 0;
        foreach (var pin in snapshot)
        {
            if (pin.RestoreFromBatch())
            {
                restored++;
            }
        }

        CloseRestoreAllPill();
        return restored;
    }

    /// <summary>Toggles all live pins between hidden and visible.</summary>
    public static void ToggleAllPinsVisibility()
    {
        if (HiddenPinCount > 0)
        {
            _ = RestoreAllHiddenPins();
        }
        else
        {
            _ = HideAllPins();
        }
    }

    private bool HideForBatch()
    {
        if (_hiddenByBatch)
        {
            return false;
        }

        _hiddenByBatch = true;
        void DoHide()
        {
            try
            {
                Hide();
                _clickThroughBadge?.Hide();
                _statusBadge?.Hide();
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip pin batch hide failed: {ex.Message}", GetType());
            }
        }

        if (Dispatcher.CheckAccess())
        {
            DoHide();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(new Action(DoHide));
        }

        return true;
    }

    private bool RestoreFromBatch()
    {
        if (!_hiddenByBatch)
        {
            return false;
        }

        _hiddenByBatch = false;
        void DoShow()
        {
            try
            {
                Show();
                if (_isClickThrough)
                {
                    _clickThroughBadge?.Show();
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip pin batch restore failed: {ex.Message}", GetType());
            }
        }

        if (Dispatcher.CheckAccess())
        {
            DoShow();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(new Action(DoShow));
        }

        return true;
    }

    private static void ShowOrUpdateRestoreAllPill(int hiddenCount)
    {
        void ShowOnDispatcher()
        {
            string label = Properties.Resources.pin_restore_pill.Replace(
                "{0}",
                hiddenCount.ToString(System.Globalization.CultureInfo.CurrentCulture),
                StringComparison.Ordinal);

            if (_restoreAllPill != null && _restoreAllPillText != null)
            {
                _restoreAllPillText.Text = label;
                _restoreAllPill.Show();
                return;
            }

            var text = new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                FontFamily = FluentSettingsTheme.BodyFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            };
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 30, 30, 34)),
                BorderBrush = NormalBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 8, 14, 8),
                Cursor = Cursors.Hand,
                Child = text,
            };
            var pill = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = border,
            };
            pill.MouseLeftButtonUp += (_, _) => _ = RestoreAllHiddenPins();
            pill.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    _ = RestoreAllHiddenPins();
                    e.Handled = true;
                }
            };
            pill.Loaded += (_, _) =>
            {
                var work = SystemParameters.WorkArea;
                pill.Left = work.Right - pill.ActualWidth - 20;
                pill.Top = work.Bottom - pill.ActualHeight - 20;
            };
            pill.Closed += (_, _) =>
            {
                if (ReferenceEquals(_restoreAllPill, pill))
                {
                    _restoreAllPill = null;
                    _restoreAllPillText = null;
                }
            };
            _restoreAllPillText = text;
            _restoreAllPill = pill;
            pill.Show();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            ShowOnDispatcher();
        }
        else
        {
            _ = dispatcher.BeginInvoke(new Action(ShowOnDispatcher));
        }
    }

    private static void CloseRestoreAllPill()
    {
        var pill = _restoreAllPill;
        if (pill == null)
        {
            return;
        }

        void CloseIt()
        {
            if (ReferenceEquals(_restoreAllPill, pill))
            {
                _restoreAllPill = null;
                _restoreAllPillText = null;
            }

            try
            {
                pill.Close();
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip pin restore pill close failed: {ex.Message}", typeof(PinImageWindow));
            }
        }

        if (pill.Dispatcher.CheckAccess())
        {
            CloseIt();
        }
        else
        {
            _ = pill.Dispatcher.BeginInvoke(new Action(CloseIt));
        }
    }

    /// <summary>Applies a Ctrl/Alt+wheel opacity step; clamps to <see cref="MinOpacity"/>..<see cref="MaxOpacity"/>.</summary>
    internal static double ApplyOpacity(double current, int wheelDelta)
        => ApplyOpacity(current, wheelDelta, fineStep: false);

    /// <summary>Applies an opacity wheel step (5% coarse or 1% fine); clamps to <see cref="MinOpacity"/>..<see cref="MaxOpacity"/>.</summary>
    internal static double ApplyOpacity(double current, int wheelDelta, bool fineStep)
    {
        double stepSize = fineStep ? 0.01 : OpacityStep;
        double step = wheelDelta > 0 ? stepSize : -stepSize;
        return Math.Clamp(Math.Round((current + step) * 100.0) / 100.0, MinOpacity, MaxOpacity);
    }

    /// <summary>
    /// Chooses <see cref="BitmapScalingMode.HighQuality"/> when downscaled or near 1:1
    /// for smooth text/edges, and <see cref="BitmapScalingMode.NearestNeighbor"/> when
    /// zoomed in (<c>&gt;= 2.0x</c>) for crisp pixel inspection.
    /// </summary>
    internal static BitmapScalingMode SelectScalingMode(double zoom)
        => zoom >= CrispPixelZoomThreshold
            ? BitmapScalingMode.NearestNeighbor
            : BitmapScalingMode.HighQuality;

    /// <summary>
    /// Computes the Win32 extended window style for toggling mouse click-through.
    /// Enabling sets both <see cref="Win32.WsExLayered"/> and <see cref="Win32.WsExTransparent"/>;
    /// disabling restores the original <see cref="Win32.WsExLayered"/> bit and clears
    /// <see cref="Win32.WsExTransparent"/>.
    /// </summary>
    internal static long ComputeClickThroughExStyle(long baseExStyle, long currentExStyle, bool enable)
    {
        if (enable)
        {
            return currentExStyle | Win32.WsExLayered | Win32.WsExTransparent;
        }

        long cleared = currentExStyle & ~(long)(Win32.WsExLayered | Win32.WsExTransparent);
        long originalLayered = baseExStyle & Win32.WsExLayered;
        return cleared | originalLayered;
    }

    /// <summary>Resets zoom to 1:1 original resolution and opacity to 100%.</summary>
    public void ResetZoomAndOpacity()
    {
        _zoom = 1.0;
        _scale.ScaleX = 1.0;
        _scale.ScaleY = 1.0;
        Opacity = 1.0;
        RenderOptions.SetBitmapScalingMode(_imageView, SelectScalingMode(_zoom));
    }

    /// <summary>Enables or disables mouse click-through (<c>WS_EX_TRANSPARENT</c>) on this pin window.</summary>
    public void SetClickThrough(bool enable)
    {
        if (_isClickThrough == enable)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            long current = Win32.GetWindowLongPtr(hwnd, Win32.GwlExStyle).ToInt64();
            if (!_baseExStyleCaptured)
            {
                _baseExStyle = current;
                _baseExStyleCaptured = true;
            }

            long updated = ComputeClickThroughExStyle(_baseExStyle, current, enable);
            Win32.SetWindowLongPtr(hwnd, Win32.GwlExStyle, new IntPtr(updated));
        }

        _isClickThrough = enable;
        _clickThroughMenuItem.IsChecked = enable;
        BorderBrush = enable ? ClickThroughBorderBrush : NormalBorderBrush;

        if (enable)
        {
            ShowClickThroughBadge();
        }
        else
        {
            CloseClickThroughBadge();
        }
    }

    private async Task CopyImageAsync()
    {
        try
        {
            bool copied = await ClipboardService.CopyBitmapAsync(_bitmap).ConfigureAwait(true);
            ShowTransientBadge(
                copied ? Properties.Resources.pin_copied : Properties.Resources.pin_copy_failed,
                copied ? Color.FromRgb(48, 175, 85) : Color.FromRgb(214, 48, 49));
        }
        catch (Exception ex)
        {
            Log.Exception($"Pin window copy image failed: {ex.Message}", ex, GetType());
            ShowTransientBadge(Properties.Resources.pin_copy_failed, Color.FromRgb(214, 48, 49));
        }
    }

    private async Task SaveImageAsync()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Properties.Resources.save_dialog_title,
                DefaultExt = PngEncoder.ExtensionFor(_settings?.DefaultSaveFormat ?? ImageFileFormat.Png),
                FileName = ScreenshotFileSaver.BuildFileName(
                    _settings?.FileNameTemplate,
                    _bitmap.PixelWidth,
                    _bitmap.PixelHeight,
                    PngEncoder.ExtensionFor(_settings?.DefaultSaveFormat ?? ImageFileFormat.Png)),
                Filter = Properties.Resources.save_dialog_filter,
                FilterIndex = PngEncoder.SaveDialogFilterIndex(_settings?.DefaultSaveFormat ?? ImageFileFormat.Png),
                AddExtension = true,
                OverwritePrompt = true,
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            string path = dialog.FileName;
            var format = PngEncoder.FormatFromPath(path);
            await PngEncoder.EncodeToFileAsync(_bitmap, path, format, _settings?.JpegQuality ?? 92).ConfigureAwait(true);
            ScreenshotFileSaver.MaybeOpenFolderAfterSave(_settings, path);
            ShowTransientBadge(
                $"{Properties.Resources.pin_saved}: {System.IO.Path.GetFileName(path)}",
                Color.FromRgb(48, 175, 85));
        }
        catch (Exception ex)
        {
            Log.Exception($"Pin window save image failed: {ex.Message}", ex, GetType());
            ShowTransientBadge(ex.Message, Color.FromRgb(214, 48, 49));
        }
    }

    /// <summary>Applies a mouse-wheel zoom factor; clamps to <see cref="MinZoom"/>..<see cref="MaxZoom"/>.</summary>
    internal static double ApplyZoom(double current, int wheelDelta)
    {
        double factor = wheelDelta > 0 ? ZoomStep : 1.0 / ZoomStep;
        return Math.Clamp(current * factor, MinZoom, MaxZoom);
    }

    private SnipSettings EffectiveSettings() => _settings?.Clone() ?? new SnipSettings();

    private void SetOpacityWithBadge(double value)
    {
        Opacity = Math.Clamp(value, MinOpacity, MaxOpacity);
        int pct = (int)Math.Round(Opacity * 100.0);
        ShowTransientBadge(
            Properties.Resources.pin_opacity_badge.Replace(
                "{0}",
                pct.ToString(System.Globalization.CultureInfo.CurrentCulture),
                StringComparison.Ordinal),
            NormalBorderBrush.Color);
    }

    private void OpenOcrWindow()
    {
        var settings = EffectiveSettings();
        var host = Application.Current?.Dispatcher;
        void Show()
        {
            try
            {
                var window = new OcrResultWindow(_bitmap, png: null, settings);
                window.Show();
                window.Activate();
            }
            catch (Exception ex)
            {
                Log.Exception($"Pin window OCR failed: {ex.Message}", ex, GetType());
            }
        }

        if (host == null || host.CheckAccess())
        {
            Show();
        }
        else
        {
            _ = host.BeginInvoke(new Action(Show));
        }
    }

    private void OpenTranslateWindow()
    {
        var settings = EffectiveSettings();
        string? error = TranslatorFactory.Validate(settings);
        if (error != null)
        {
            ShowTransientBadge(error, Color.FromRgb(214, 48, 49));
            return;
        }

        var host = Application.Current?.Dispatcher;
        void Show()
        {
            try
            {
                var window = new TranslateResultWindow(_bitmap, png: null, settings);
                window.Show();
                window.Activate();
            }
            catch (Exception ex)
            {
                Log.Exception($"Pin window translate failed: {ex.Message}", ex, GetType());
            }
        }

        if (host == null || host.CheckAccess())
        {
            Show();
        }
        else
        {
            _ = host.BeginInvoke(new Action(Show));
        }
    }

    private void OpenInEditor()
    {
        var settings = EffectiveSettings();
        try
        {
            Hide();
            _clickThroughBadge?.Hide();
            _statusBadge?.Hide();
            SnipController.StartPinnedBitmapEdit(
                settings,
                (title, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() => ShowTransientBadge(title, NormalBorderBrush.Color)));
                },
                _bitmap,
                onCompleted: () =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_hiddenByBatch && IsLoaded)
                        {
                            Show();
                            if (_isClickThrough)
                            {
                                _clickThroughBadge?.Show();
                            }
                        }
                    }));
                });
        }
        catch (Exception ex)
        {
            Log.Exception($"Pin window reopen editor failed: {ex.Message}", ex, GetType());
            if (!_hiddenByBatch)
            {
                Show();
            }
        }
    }

    /// <summary>
    /// Shows a small self-dismissing status pill at the pin's bottom edge
    /// (success / failure of copy and save, or opacity feedback). Updates the
    /// existing pill in place when open so wheel stepping never churns HWNDs.
    /// </summary>
    private void ShowTransientBadge(string message, Color color)
    {
        if (_statusBadge != null && _statusBadgeBorder != null && _statusBadgeText != null)
        {
            _statusBadgeText.Text = message;
            _statusBadgeBorder.BorderBrush = new SolidColorBrush(color);
            _statusBadge.Show();
            RepositionStatusBadge();
            _statusBadgeTimer?.Stop();
            _statusBadgeTimer?.Start();
            return;
        }

        var text = new TextBlock
        {
            Text = message,
            Foreground = Brushes.White,
            FontFamily = FluentSettingsTheme.BodyFont,
            FontSize = 12,
            MaxWidth = 320,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var pill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(235, 30, 30, 34)),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4, 10, 4),
            Child = text,
        };

        var badge = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = pill,
        };
        badge.Deactivated += (sender, e) =>
        {
            // A click anywhere else dismisses immediately; the timer is the fallback.
            _statusBadgeTimer?.Stop();
            CloseStatusBadge();
        };
        badge.MouseLeftButtonDown += (sender, e) => CloseStatusBadge();
        _statusBadgeBorder = pill;
        _statusBadgeText = text;
        _statusBadge = badge;

        badge.Show();
        RepositionStatusBadge();

        if (_statusBadgeTimer == null)
        {
            _statusBadgeTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            _statusBadgeTimer.Tick += (_, _) =>
            {
                _statusBadgeTimer.Stop();
                CloseStatusBadge();
            };
        }

        _statusBadgeTimer.Stop();
        _statusBadgeTimer.Start();
    }

    private void RepositionStatusBadge()
    {
        var badge = _statusBadge;
        if (badge == null)
        {
            return;
        }

        try
        {
            double w = badge.ActualWidth > 0 ? badge.ActualWidth : badge.Width;
            double h = badge.ActualHeight > 0 ? badge.ActualHeight : badge.Height;
            badge.Left = Left + Math.Max(0, (ActualWidth - w) / 2);
            badge.Top = Top + Math.Max(0, ActualHeight - h - 8);
        }
        catch (Exception ex)
        {
            Log.Warn($"Pin status badge reposition failed: {ex.Message}", GetType());
        }
    }

    private void CloseStatusBadge()
    {
        var badge = _statusBadge;
        _statusBadge = null;
        _statusBadgeBorder = null;
        _statusBadgeText = null;
        if (badge == null)
        {
            return;
        }

        try
        {
            badge.Close();
        }
        catch (Exception ex)
        {
            Log.Exception($"Failed to close pin status badge: {ex.Message}", ex, GetType());
        }
    }

    private void ShowClickThroughBadge()
    {
        if (_clickThroughBadge is not null)
        {
            RepositionClickThroughBadge();
            return;
        }

        var btn = new Button
        {
            Content = Properties.Resources.pin_badge_exit_click_through,
            Padding = new Thickness(8, 3, 8, 3),
            FontFamily = FluentSettingsTheme.BodyFont,
            FontSize = 11,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(235, 30, 30, 34)),
            BorderBrush = ClickThroughBorderBrush,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        btn.Click += (sender, e) => SetClickThrough(false);

        var badge = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = btn,
        };
        badge.PreviewKeyDown += (sender, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SetClickThrough(false);
                e.Handled = true;
            }
        };

        _clickThroughBadge = badge;
        badge.Show();
        RepositionClickThroughBadge();
    }

    private void RepositionClickThroughBadge()
    {
        if (_clickThroughBadge is null)
        {
            return;
        }

        double badgeW = _clickThroughBadge.ActualWidth > 0 ? _clickThroughBadge.ActualWidth : 88;
        _clickThroughBadge.Left = Left + Math.Max(0, ActualWidth - badgeW);
        _clickThroughBadge.Top = Math.Max(0, Top - 26);
    }

    private void CloseClickThroughBadge()
    {
        if (_clickThroughBadge is null)
        {
            return;
        }

        var badge = _clickThroughBadge;
        _clickThroughBadge = null;
        try
        {
            badge.Close();
        }
        catch (Exception ex)
        {
            Log.Exception($"Failed to close click-through badge: {ex.Message}", ex, GetType());
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) == ModifierKeys.Control
            || (mods & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            bool fine = (mods & ModifierKeys.Shift) == ModifierKeys.Shift;
            SetOpacityWithBadge(ApplyOpacity(Opacity, e.Delta, fine));
        }
        else
        {
            _zoom = ApplyZoom(_zoom, e.Delta);
            _scale.ScaleX = _zoom;
            _scale.ScaleY = _zoom;
            RenderOptions.SetBitmapScalingMode(_imageView, SelectScalingMode(_zoom));
        }

        e.Handled = true;
    }

    private void PlaceNearCursor()
    {
        double cursorX = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width / 2);
        double cursorY = SystemParameters.WorkArea.Top + (SystemParameters.WorkArea.Height / 2);
        double dpi = 1.0;
        Rect workDip = SystemParameters.WorkArea;

        try
        {
            var capture = new Win32CaptureService();
            var screens = capture.GetScreens();
            var screen = Win32CaptureService.GetScreenAtCursor(screens);
            dpi = screen.DpiScale <= 0 ? 1.0 : screen.DpiScale;
            workDip = new Rect(
                screen.WorkingArea.X / dpi,
                screen.WorkingArea.Y / dpi,
                screen.WorkingArea.Width / dpi,
                screen.WorkingArea.Height / dpi);

            if (Win32.GetCursorPos(out var pt))
            {
                cursorX = pt.X / dpi;
                cursorY = pt.Y / dpi;
            }
        }
        catch (Exception ex)
        {
            // Fall back to primary work area / center.
            Log.Exception($"Pin window placement probe failed: {ex.Message}", ex, GetType());
        }

        double initialZoom = BitmapPreview.ComputeInitialPinZoom(
            _bitmap.PixelWidth,
            _bitmap.PixelHeight,
            _bitmap.DpiX,
            _bitmap.DpiY,
            workDip.Width,
            workDip.Height,
            MinZoom);
        if (Math.Abs(initialZoom - _zoom) > 1e-4)
        {
            _zoom = initialZoom;
            _scale.ScaleX = _zoom;
            _scale.ScaleY = _zoom;
            RenderOptions.SetBitmapScalingMode(_imageView, SelectScalingMode(_zoom));
            UpdateLayout();
        }

        double left = cursorX + 12;
        double top = cursorY + 12;

        if (left + ActualWidth > workDip.Right)
        {
            left = Math.Max(workDip.Left, workDip.Right - ActualWidth);
        }

        if (top + ActualHeight > workDip.Bottom)
        {
            top = Math.Max(workDip.Top, workDip.Bottom - ActualHeight);
        }

        Left = left;
        Top = top;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Not async void: Ctrl+C / Ctrl+S are fire-and-forget, so route them
        // through SafeFireAndForget like the context-menu items — a fault
        // there is logged instead of escaping as an unhandled Dispatcher
        // exception in the host. The synchronous keys stay synchronous.
        try
        {
            if (e.Key == Key.Escape)
            {
                if (_isClickThrough)
                {
                    SetClickThrough(false);
                }
                else
                {
                    Close();
                }

                e.Handled = true;
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (e.Key == Key.C)
                {
                    e.Handled = true;
                    SafeFireAndForget.Run(
                        () => CopyImageAsync(),
                        "PinImageWindow.CopyImageAsync (Ctrl+C)",
                        typeof(PinImageWindow));
                }
                else if (e.Key == Key.S)
                {
                    e.Handled = true;
                    SafeFireAndForget.Run(
                        () => SaveImageAsync(),
                        "PinImageWindow.SaveImageAsync (Ctrl+S)",
                        typeof(PinImageWindow));
                }
                else if (e.Key == Key.D0 || e.Key == Key.NumPad0)
                {
                    e.Handled = true;
                    ResetZoomAndOpacity();
                }
                else if (e.Key == Key.T)
                {
                    e.Handled = true;
                    SetClickThrough(!_isClickThrough);
                }
                else if (e.Key == Key.O)
                {
                    e.Handled = true;
                    OpenOcrWindow();
                }
                else if (e.Key == Key.E)
                {
                    e.Handled = true;
                    OpenInEditor();
                }
            }
            else if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (e.Key == Key.O)
                {
                    e.Handled = true;
                    OpenOcrWindow();
                }
                else if (e.Key == Key.T)
                {
                    e.Handled = true;
                    OpenTranslateWindow();
                }
                else if (e.Key == Key.E)
                {
                    e.Handled = true;
                    OpenInEditor();
                }
                else if (e.Key == Key.H)
                {
                    e.Handled = true;
                    _ = HideAllPins();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"PinImageWindow key handler failed: {ex.Message}", ex, GetType());
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1)
        {
            return;
        }

        _dragging = true;
        _dragStart = e.GetPosition(this);
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var screen = PointToScreen(e.GetPosition(this));

        // PointToScreen returns device pixels; Window Left/Top are DIPs.
        var source = PresentationSource.FromVisual(this);
        double dx = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dy = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        Left = (screen.X * dx) - _dragStart.X;
        Top = (screen.Y * dy) - _dragStart.Y;
    }
}
