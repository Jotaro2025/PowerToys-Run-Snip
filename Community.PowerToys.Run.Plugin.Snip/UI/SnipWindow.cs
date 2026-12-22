// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Fullscreen borderless window that hosts the screenshot capture, selection,
/// and annotation UI. Confirm / copy / save / cancel end the session; OCR /
/// image-translate / pin keep the overlay (hide while a result window is open,
/// then restore) so the user can annotate again on the same capture.
/// </summary>
public sealed partial class SnipWindow : Window
{
    private static readonly Color ChromeColor = Color.FromRgb(80, 220, 100);

    private static readonly SolidColorBrush SnapHoverStroke = CreateFrozenBrush(72, 210, 110);

    private static readonly SolidColorBrush SnapWindowStroke = CreateFrozenBrush(0, 183, 255);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Subtle hint that screenshot mode is active (no selection yet).</summary>
    private readonly SolidColorBrush _idleDimBrush = new SolidColorBrush(Color.FromArgb(88, 0, 0, 0));

    /// <summary>Stronger dim outside the selected region.</summary>
    private readonly SolidColorBrush _selectionDimBrush = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0));

    private readonly Int32Rect _physicalBounds;

    /// <summary>Physical bounds of each real monitor when the overlay spans the virtual desktop; else empty.</summary>
    private readonly Int32Rect[] _monitorBounds;

    /// <summary>True when the overlay covers several monitors (virtual desktop capture).</summary>
    private readonly bool _spansMonitors;
    private readonly Canvas _root;

    private readonly SnipBackground _screenshotImage;
    private readonly System.Windows.Shapes.Path _dimPath;
    private readonly Border _inputCatcher;
    private readonly AnnotationCanvas _annoCanvas;
    private readonly SelectionAdorner _adorner;
    private readonly SnipToolbar _toolbar;
    private readonly MagnifierHud _magnifier;
    private readonly System.Windows.Shapes.Rectangle _snapPreviewRect;
    private readonly System.Collections.Generic.IReadOnlyList<WindowSnapService.SnapCandidate> _windowCandidates;
    private readonly SnipSettings _settings;
    private readonly ICaptureService _captureService = CaptureFactory.Create();

    private System.Windows.Media.Imaging.WriteableBitmap? _source;
    private Size _logicalSize;
    private double _dpiScale;
    private Rect _selection;
    private bool _hasSelection;
    private bool _dragCreating;
    private Point _dragStartPoint;
    private Rect _dragStartSelection;
    private bool _dragMovingHandle;
    private Rect? _hoveredSnapDipRect;
    private Point _lastHoverDipPoint;
    private MouseEventArgs? _lastHandledMouseMove;

    // Reusable selection geometries — mutated in place per mouse move instead of
    // reallocating (and re-tessellating the XOR) on every drag frame.
    private RectangleGeometry _dimOuterGeometry = null!;

    private RectangleGeometry _dimInnerGeometry = new RectangleGeometry();

    private CombinedGeometry _dimCombinedGeometry = null!;

    private RectangleGeometry _annoCanvasClipGeometry = null!;
    // Cross-dispatcher state: the overlay lives on the snip STA while OCR /
    // translate children live on the host dispatcher, so these are written on
    // one dispatcher and read on the other. volatile gives visibility of the
    // latest write; it does not make check-then-act sequences atomic, which
    // is why the host callback re-checks _hiddenForSessionChild and child
    // cleanup compares by reference. A lock is deliberately not held across
    // Window.Show/Close (dispatcher affinity / re-entrancy).
    private volatile bool _disposed;
    private bool _exportBusy;

    /// <summary>Modeless OCR/translate window opened without ending the snip session.</summary>
    private volatile Window? _sessionChild;

    /// <summary>True when the overlay was <see cref="Window.Hide"/> for a session child.</summary>
    private volatile bool _hiddenForSessionChild;

    public SnipWindow(
        System.Windows.Media.Imaging.WriteableBitmap source,
        ScreenInfo screen,
        EditRequest request,
        SnipSettings? settings = null,
        System.Collections.Generic.IReadOnlyList<ScreenInfo>? monitors = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(request);

        _settings = settings ?? new SnipSettings();

        _source = source;
        _physicalBounds = new Int32Rect(
            (int)screen.Bounds.X,
            (int)screen.Bounds.Y,
            (int)screen.Bounds.Width,
            (int)screen.Bounds.Height);
        _dpiScale = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
        _logicalSize = new Size(_physicalBounds.Width / _dpiScale, _physicalBounds.Height / _dpiScale);
        _spansMonitors = screen.DeviceName == Win32CaptureService.VirtualDesktopName && monitors is { Count: > 1 };
        _monitorBounds = _spansMonitors
            ? monitors!.Select(m => new Int32Rect((int)m.Bounds.X, (int)m.Bounds.Y, (int)m.Bounds.Width, (int)m.Bounds.Height)).ToArray()
            : [];

        // Window configuration: borderless, topmost, full coverage.
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = _physicalBounds.X / _dpiScale;
        Top = _physicalBounds.Y / _dpiScale;
        Width = _logicalSize.Width;
        Height = _logicalSize.Height;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
        Title = Properties.Resources.plugin_name;

        // Overlay may show a downsampled preview for large (near-fullscreen)
        // captures so WPF paints less; _source stays full-res for mosaic /
        // BuildResultBitmap / OCR / translate / save / copy.
        _screenshotImage = new SnipBackground
        {
            Source = BitmapPreview.ForOverlay(source),
            Width = _logicalSize.Width,
            Height = _logicalSize.Height,
            IsHitTestVisible = false,
        };

        _dimPath = new System.Windows.Shapes.Path
        {
            Fill = _idleDimBrush,
            IsHitTestVisible = false,
        };

        _inputCatcher = new Border
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = true,
            Width = _logicalSize.Width,
            Height = _logicalSize.Height,
        };

        var initialStroke = request.DefaultStroke
            ?? SnipSettings.ParseColorHexOrDefault(_settings.LastStrokeColorHex, Color.FromRgb(238, 32, 77));
        double initialWidth = request.DefaultStrokeWidth > 0 ? request.DefaultStrokeWidth : (_settings.LastStrokeWidth > 0 ? _settings.LastStrokeWidth : 3.0);

        _annoCanvas = new AnnotationCanvas
        {
            SourceBitmap = source,
            SourceOffset = new Point(0, 0),
            SourceDpiScale = _dpiScale,
            ActiveTool = request.InitialTool,
            CurrentStroke = initialStroke,
            CurrentStrokeWidth = initialWidth,
            Width = _logicalSize.Width,
            Height = _logicalSize.Height,
            ClipToBounds = true,
            IsHitTestVisible = true,
            Focusable = true,
            Visibility = Visibility.Collapsed,
        };
        _annoCanvas.HistoryChanged += (sender, e) =>
            _toolbar?.NotifyHistory(_annoCanvas.UndoDepth, _annoCanvas.RedoDepth);
        _toolbar = new SnipToolbar(request) { Visibility = Visibility.Collapsed };
        if (_toolbar.ActiveTool != null)
        {
            _annoCanvas.ActiveTool = _toolbar.ActiveTool;
        }

        _toolbar.ToolChanged += OnToolbarToolChanged;
        _toolbar.MosaicEffectChanged += (sender, effect) => _annoCanvas.CurrentMosaicEffect = effect;
        _toolbar.ColorChanged += (sender, c) =>
        {
            _annoCanvas.CurrentStroke = c;
            PersistAnnotationBrush(c, _annoCanvas.CurrentStrokeWidth);
        };
        _toolbar.StrokeWidthChanged += (sender, w) =>
        {
            _annoCanvas.CurrentStrokeWidth = w;
            PersistAnnotationBrush(_annoCanvas.CurrentStroke, w);
        };
        _toolbar.UndoClicked += (sender, e) => _annoCanvas.Undo();
        _toolbar.RedoClicked += (sender, e) => _annoCanvas.Redo();
        // Not async lambdas: an async void handler would let any fault escape
        // to the Dispatcher. SafeFireAndForget observes and logs instead.
        _toolbar.SaveClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoSaveAsync(), "SnipWindow.DoSaveAsync", typeof(SnipWindow));
        _toolbar.ExtractTextClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoExtractTextAsync(), "SnipWindow.DoExtractTextAsync", typeof(SnipWindow));
        _toolbar.ScanQrClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoExtractTextAsync(), "SnipWindow.DoExtractTextAsync (scan QR)", typeof(SnipWindow));
        _toolbar.TranslateImageClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoTranslateImageAsync(), "SnipWindow.DoTranslateImageAsync", typeof(SnipWindow));
        _toolbar.PinClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoPinAsync(), "SnipWindow.DoPinAsync", typeof(SnipWindow));
        _toolbar.CancelClicked += (sender, e) =>
        {
            // After scroll stop: Cancel discards frames only (same as Esc), not the whole snip.
            if (_scrollController is { HasTiles: true, IsActive: false })
            {
                SafeFireAndForget.Run(
                    () => DiscardScrollTilesAsync(),
                    "SnipWindow.DiscardScrollTilesAsync",
                    typeof(SnipWindow));
                return;
            }

            Cancel();
        };
        _toolbar.ConfirmClicked += (sender, e) =>
            SafeFireAndForget.Run(() => DoConfirmAsync(), "SnipWindow.DoConfirmAsync", typeof(SnipWindow));
        _toolbar.ScrollCaptureClicked += OnScrollCaptureToggled;
        _toolbar.ScrollUpCaptureClicked += OnScrollUpCaptureToggled;
        _toolbar.RecordGifClicked += OnRecordGifToggled;

        _root = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        _root.Children.Add(_screenshotImage);
        Canvas.SetLeft(_screenshotImage, 0);
        Canvas.SetTop(_screenshotImage, 0);

        _root.Children.Add(_dimPath);

        // _inputCatcher sits below the annotation/adorner layers so clicks
        // inside the selection reach AnnotationCanvas, while clicks outside
        // still start a new selection drag.
        _root.Children.Add(_inputCatcher);
        Canvas.SetLeft(_inputCatcher, 0);
        Canvas.SetTop(_inputCatcher, 0);
        Panel.SetZIndex(_inputCatcher, 1);

        _root.Children.Add(_annoCanvas);
        Canvas.SetLeft(_annoCanvas, 0);
        Canvas.SetTop(_annoCanvas, 0);
        Panel.SetZIndex(_annoCanvas, 10);

        // Border + 8 resize handles are added directly to root so they sit
        // above AnnotationCanvas but do not block pointer events elsewhere.
        // Snapshot visible desktop windows before our fullscreen overlay covers them.
        _windowCandidates = WindowSnapService.CaptureTopLevelWindows(IntPtr.Zero);

        _snapPreviewRect = new System.Windows.Shapes.Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 183, 255)),
            StrokeThickness = 2,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _root.Children.Add(_snapPreviewRect);
        Panel.SetZIndex(_snapPreviewRect, 15);

        _adorner = new SelectionAdorner(_root);
        _adorner.HandleDrag += OnHandleDrag;

        _root.Children.Add(_toolbar);
        Panel.SetZIndex(_toolbar, 30);

        _magnifier = new MagnifierHud(_root);

        Content = _root;

        _inputCatcher.MouseLeftButtonDown += OnRootPointerPressed;
        _inputCatcher.MouseMove += OnRootPointerMoved;
        _inputCatcher.MouseLeftButtonUp += OnRootPointerReleased;

        // Also listen on root so drags that start on the catcher keep
        // receiving move/release even when the pointer leaves its bounds.
        _root.MouseMove += OnRootPointerMoved;
        _root.MouseLeftButtonUp += OnRootPointerReleased;

        // Tunnel so Esc closes immediately even when a child (e.g. inline TextBox) has focus.
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;

        // Right-click cancels the whole session (same as Esc / Cancel toolbar),
        // including mid-drag selection. Toolbar buttons only use left click.
        PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;

        // Pre-fill selection for full-screen / active-window; otherwise idle dim until drag.
        if (request.InitialSelection is { } sel && sel.Width >= 5 && sel.Height >= 5)
        {
            _selection = sel;
            _hasSelection = true;
        }

        UpdateSelectionVisuals();
    }

    public EditResult? Result { get; private set; }

    private bool ShouldShowSelectionVignette()
        => _hasSelection
           || (_dragCreating && _selection.Width >= 5 && _selection.Height >= 5);

    // -----------------------------------------------------------------------------------
    //  Window lifecycle
    // -----------------------------------------------------------------------------------
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyNativePhysicalBounds();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyNativePhysicalBounds();

        // The window may render at a different DPI than ScreenInfo reported
        // (e.g. DPI-unaware host process or monitor changes): WPF would then
        // stretch every DIP-sized child by the mismatch ratio and the overlay
        // preview/selection/hole all land offset from the screen content. Trust
        // the window's actual DPI for every DIP <-> physical conversion.
        double windowDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (Math.Abs(windowDpi - _dpiScale) > 0.0001)
        {
            ApplyWindowDpiScale(windowDpi);
            ApplyNativePhysicalBounds();
        }

        Activate();
        _annoCanvas.Focus();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _ = Win32.SetForegroundWindow(hwnd);
        }

        Log.Info(
            $"Snip overlay loaded: {_physicalBounds.Width}x{_physicalBounds.Height} dpi={VisualTreeHelper.GetDpi(this).DpiScaleX:F3}",
            GetType());

        // Warm the OCR engine only after the overlay has been painted. Starting
        // it in the constructor (or on Loaded) races the capture/D3D first frame;
        // on GPU backends that can blank the overlay. ApplicationIdle runs after
        // the render queue, and the short delay lets the compositor settle.
        if (_settings.PrewarmOcrOnCapture)
        {
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() => StartOcrPrewarm()));
        }
    }

    private void StartOcrPrewarm()
    {
        var settings = _settings;
        SafeFireAndForget.Run(
            () => Task.Run(
                async () =>
                {
                    try
                    {
                        await Task.Delay(300).ConfigureAwait(false);
                        OcrService.Prewarm(settings);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Snip OCR prewarm failed: {ex.Message}", GetType());
                    }
                }),
            "SnipWindow.StartOcrPrewarm",
            typeof(SnipWindow));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        DismissSessionChild(restoreOverlay: false);
        CleanupResources();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_spansMonitors)
        {
            return;
        }

        // WPF resizes the window to the suggested rect; keep our physical virtual-desktop rect
        // and switch every DIP layout to the new window DPI instead.
        ApplyWindowDpiScale(newDpi.DpiScaleX);
        Dispatcher.BeginInvoke(new Action(ApplyNativePhysicalBounds), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Re-derives the DIP layout from the fixed physical bounds for a new window DPI scale.
    /// Only used when the overlay spans monitors; single-monitor sessions keep the monitor DPI.
    /// </summary>
    private void ApplyWindowDpiScale(double scale)
    {
        if (scale <= 0 || Math.Abs(scale - _dpiScale) < 0.0001)
        {
            return;
        }

        double ratio = _dpiScale / scale;
        _dpiScale = scale;
        _logicalSize = new Size(_physicalBounds.Width / scale, _physicalBounds.Height / scale);
        Width = _logicalSize.Width;
        Height = _logicalSize.Height;
        _screenshotImage.Width = _logicalSize.Width;
        _screenshotImage.Height = _logicalSize.Height;
        _inputCatcher.Width = _logicalSize.Width;
        _inputCatcher.Height = _logicalSize.Height;
        _annoCanvas.Width = _logicalSize.Width;
        _annoCanvas.Height = _logicalSize.Height;
        _annoCanvas.SourceDpiScale = scale;
        if (_hasSelection || _dragCreating)
        {
            _selection = new Rect(_selection.X * ratio, _selection.Y * ratio, _selection.Width * ratio, _selection.Height * ratio);
        }

        UpdateSelectionVisuals();
    }

    /// <summary>
    /// DIP rect (overlay coordinates) of the monitor that holds most of <paramref name="selection"/>;
    /// the whole overlay when it covers a single monitor.
    /// </summary>
    private Rect MonitorAreaFor(Rect selection)
    {
        var whole = new Rect(0, 0, _logicalSize.Width, _logicalSize.Height);
        if (_monitorBounds.Length == 0)
        {
            return whole;
        }

        var center = new Point(selection.X + (selection.Width / 2), selection.Y + (selection.Height / 2));
        Rect best = Rect.Empty;
        double bestScore = double.NegativeInfinity;
        foreach (var m in _monitorBounds)
        {
            var dip = new Rect(
                (m.X - _physicalBounds.X) / _dpiScale,
                (m.Y - _physicalBounds.Y) / _dpiScale,
                m.Width / _dpiScale,
                m.Height / _dpiScale);
            if (dip.Contains(center))
            {
                return dip;
            }

            var overlap = Rect.Intersect(dip, selection);
            double score = overlap.IsEmpty ? -DistanceSquared(dip, center) : overlap.Width * overlap.Height;
            if (score > bestScore)
            {
                bestScore = score;
                best = dip;
            }
        }

        return best.IsEmpty ? whole : best;
    }

    private static double DistanceSquared(Rect r, Point p)
    {
        double dx = Math.Max(Math.Max(r.Left - p.X, 0), p.X - r.Right);
        double dy = Math.Max(Math.Max(r.Top - p.Y, 0), p.Y - r.Bottom);
        return (dx * dx) + (dy * dy);
    }

    /// <summary>
    /// Force the native window to cover the monitor in physical pixels; WPF
    /// layout rounding can otherwise leave a 1px gap on scaled displays.
    /// </summary>
    private void ApplyNativePhysicalBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        Win32.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            _physicalBounds.X,
            _physicalBounds.Y,
            _physicalBounds.Width,
            _physicalBounds.Height,
            Win32.SwpNoZOrder | Win32.SwpShowWindow);
    }

    // -----------------------------------------------------------------------------------
    //  Cleanup
    // -----------------------------------------------------------------------------------
    private void CleanupResources()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        CancelGifSessionDiscard();

        try
        {
            DetachScrollController(_scrollController);
            _scrollController?.Cancel();
        }
        catch (Exception ex)
        {
            // Best-effort; keep going with teardown.
            Log.Exception($"SnipWindow scroll cancel failed: {ex.Message}", ex, GetType());
        }

        _scrollController = null;
        ClearScrollCaptureHole();

        // Drop all references to the full-screen capture; WPF bitmaps are
        // reclaimed by the GC (they can be tens of MB).
        _screenshotImage.Source = null!;
        _annoCanvas.SourceBitmap = null;
    }

    // -----------------------------------------------------------------------------------
    //  Util
    // -----------------------------------------------------------------------------------
    private static Rect NormalizeRect(Point a, Point b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        var w = Math.Max(1, Math.Abs(a.X - b.X));
        var h = Math.Max(1, Math.Abs(a.Y - b.Y));
        return new Rect(x, y, w, h);
    }

    private void PersistAnnotationBrush(Color stroke, double width)
    {
        string hex = SnipSettings.FormatColorHex(stroke);
        _settings.LastStrokeColorHex = hex;
        _settings.LastStrokeWidth = width;
        SnipSettingsPersister.SchedulePersist(
        [
            SnipSettingsPersister.OptionPatch.Text("LastStrokeColorHex", hex),
            SnipSettingsPersister.OptionPatch.Number("LastStrokeWidth", width),
        ]);
    }

    private void UpdateMagnifierAt(Point dipPoint)
    {
        if (_scrollController is { IsActive: true })
        {
            _magnifier.Hide();
            return;
        }

        bool showGrid = !_hasSelection || _dragCreating || _dragMovingHandle;
        if (_source == null)
        {
            return;
        }

        _magnifier.UpdateAt(
            _source,
            _dpiScale,
            dipPoint,
            showGrid,
            _selection,
            dragging: _dragCreating || _dragMovingHandle,
            MonitorAreaFor(new Rect(dipPoint.X, dipPoint.Y, 1, 1)));
    }

    private void CopySampledColorToClipboard(bool copyRgb)
    {
        _magnifier.CopySampledColorToClipboard(copyRgb);
    }
}
