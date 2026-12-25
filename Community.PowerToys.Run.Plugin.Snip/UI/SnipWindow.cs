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
    private static readonly SolidColorBrush SnapHoverStroke = CreateFrozenBrush(76, 194, 255);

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
    private readonly ScreenInfo _screen;
    private readonly System.Collections.Generic.IReadOnlyList<ScreenInfo> _monitors;
    private readonly Border _selectionSizeLabel;
    private readonly TextBlock _selectionSizeText;
    private readonly SnipSettings _settings;
    private readonly ICaptureService _captureService = CaptureFactory.Create();

    // Single-flight export guard spanning the whole confirm/copy/save
    // operation (build + encode + clipboard/file write), not just the encode.
    // Cancel()/close invalidate it, so a late completion after Esc cannot
    // write the clipboard, write a file, or overwrite Result.
    private readonly ExportOperationGuard _exportGuard = new();

    private System.Windows.Media.Imaging.WriteableBitmap? _source;
    private Size _logicalSize;

    // Source pixels per overlay DIP. For a capture this equals the window DPI
    // scale; when editing an existing image scaled down to fit the monitor it
    // is larger, so export still maps back to the original resolution.
    private double _dpiScale;

    // Physical pixels per DIP of the overlay window itself (monitor DPI).
    // Only window placement / logical size use this; source mapping uses
    // _dpiScale. The two are identical for capture sessions.
    private double _windowDpiScale;

    // Editing an existing image (clipboard / file / history): the DIP rect the
    // image occupies in the overlay, or Rect.Empty for a capture session.
    // Selection is clamped to it and desktop window snapping is disabled.
    private Rect _imageRect = Rect.Empty;
    private Rect _selection;
    private bool _hasSelection;
    private bool _dragCreating;
    private Point _dragStartPoint;
    private Rect _dragStartSelection;
    private bool _dragMovingHandle;
    private Rect? _hoveredSnapDipRect;
    private System.Windows.Media.Brush? _lastSnapStroke;
    private Point _lastHoverDipPoint;
    private MouseEventArgs? _lastHandledMouseMove;

    // Last size-label text/density measured: UpdateSelectionVisuals runs
    // per mouse move, but the label text only changes when the rounded
    // pixel size (or ratio) does, so identical text reuses DesiredSize
    // instead of forcing a Measure/layout pass every move.
    private string? _lastSelectionSizeLabelText;
    private double _lastSelectionSizeLabelDpiScale = -1;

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

    private bool ExportBusy => _exportGuard.IsBusy;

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
        _screen = screen;
        _monitors = monitors ?? [];

        _source = source;
        _physicalBounds = new Int32Rect(
            (int)screen.Bounds.X,
            (int)screen.Bounds.Y,
            (int)screen.Bounds.Width,
            (int)screen.Bounds.Height);
        _windowDpiScale = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
        _imageRect = request.ImageRect is { Width: > 0, Height: > 0 } imageRect ? imageRect : Rect.Empty;
        _dpiScale = !_imageRect.IsEmpty && request.SourcePixelsPerDip > 0
            ? request.SourcePixelsPerDip
            : _windowDpiScale;
        _logicalSize = new Size(_physicalBounds.Width / _windowDpiScale, _physicalBounds.Height / _windowDpiScale);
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
        Left = _physicalBounds.X / _windowDpiScale;
        Top = _physicalBounds.Y / _windowDpiScale;
        Width = _logicalSize.Width;
        Height = _logicalSize.Height;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
        Title = Properties.Resources.plugin_name;

        // Overlay may show a downsampled preview for large (near-fullscreen)
        // captures so WPF paints less; _source stays full-res for mosaic /
        // BuildResultBitmap / OCR / translate / save / copy.
        // Capture: the background covers the whole overlay. Image edit: it is
        // the centered image rect, with the dim mask darkening everything else.
        _screenshotImage = new SnipBackground
        {
            Source = BitmapPreview.ForOverlay(source),
            Width = _imageRect.IsEmpty ? _logicalSize.Width : _imageRect.Width,
            Height = _imageRect.IsEmpty ? _logicalSize.Height : _imageRect.Height,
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

            // Mosaic sampling maps (annotation DIP + SourceOffset) * scale to
            // source pixels, so the offset is the negated image origin.
            SourceOffset = _imageRect.IsEmpty ? new Point(0, 0) : new Point(-_imageRect.X, -_imageRect.Y),
            SourceDpiScale = _dpiScale,
            ActiveTool = request.InitialTool,
            CurrentStroke = initialStroke,
            CurrentStrokeWidth = initialWidth,
            TextBackgroundEnabled = request.TextBackgroundEnabled,
            TextBackgroundColor = request.TextBackgroundColor,
            TextBackgroundOpacity = Math.Clamp(request.TextBackgroundOpacityPercent, 0, 100) / 100.0,
            Width = _logicalSize.Width,
            Height = _logicalSize.Height,
            ClipToBounds = true,
            IsHitTestVisible = true,
            Focusable = true,
            Visibility = Visibility.Collapsed,
        };
        _annoCanvas.HistoryChanged += (sender, e) =>
            _toolbar?.NotifyHistory(_annoCanvas.UndoDepth, _annoCanvas.RedoDepth);
        _annoCanvas.SelectedAnnotationChanged += (sender, selected) =>
        {
            _toolbar?.SyncSelectedAnnotation(selected);
            if (_toolbar?.Visibility == Visibility.Visible)
            {
                PositionToolbar();
            }
        };
        _toolbar = new SnipToolbar(request) { Visibility = Visibility.Collapsed };
        if (_toolbar.ActiveTool != null)
        {
            _annoCanvas.ActiveTool = _toolbar.ActiveTool;
        }

        _toolbar.ToolChanged += OnToolbarToolChanged;
        _toolbar.MosaicEffectChanged += (sender, effect) =>
        {
            _annoCanvas.CommitInlineText();
            _annoCanvas.CurrentMosaicEffect = effect;
        };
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
        _toolbar.CustomColorPicked += (sender, c) =>
        {
            _settings.RecentColors = RecentColors.Add(_settings.RecentColors, c);
            _toolbar.SetRecentColors(RecentColors.Parse(_settings.RecentColors));
            SnipSettingsPersister.SchedulePersist(
            [
                SnipSettingsPersister.OptionPatch.Text("RecentColors", _settings.RecentColors),
            ]);
        };
        _toolbar.TextBackgroundToggled += (sender, enabled) =>
        {
            _annoCanvas.TextBackgroundEnabled = enabled;
            _settings.TextBackgroundEnabled = enabled;
            SnipSettingsPersister.SchedulePersist(
            [
                SnipSettingsPersister.OptionPatch.Bool("TextBackgroundEnabled", enabled),
            ]);
        };
        _toolbar.UndoClicked += (sender, e) => _annoCanvas.Undo();
        _toolbar.RedoClicked += (sender, e) => _annoCanvas.Redo();
        _toolbar.FontSizeStepClicked += (sender, steps) => _annoCanvas.AdjustFontSize(steps);
        _annoCanvas.FontSizeChanged += (sender, size) => _toolbar.SetFontSize(size);
        _toolbar.HelpClicked += (sender, e) =>
        {
            // Help is keyboard-modal and takes focus; commit the text
            // first so Enter/Esc there cannot act on a hidden editor.
            _annoCanvas.CommitInlineText();
            ToggleShortcutHelp();
        };

        // Not async lambdas: an async void handler would let any fault escape
        // to the Dispatcher. SafeFireAndForget observes and logs instead.
        // Actions that read the annotations first commit any inline text
        // being edited: toolbar clicks do not move keyboard focus, so the
        // text box would otherwise still be open (and its text missing
        // from the export) when the action runs.
        _toolbar.SaveClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoSaveAsync(), "SnipWindow.DoSaveAsync", typeof(SnipWindow));
        };
        _toolbar.ExtractTextClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoExtractTextAsync(), "SnipWindow.DoExtractTextAsync", typeof(SnipWindow));
        };
        _toolbar.ScanQrClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoExtractTextAsync(), "SnipWindow.DoExtractTextAsync (scan QR)", typeof(SnipWindow));
        };
        _toolbar.TranslateImageClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoTranslateImageAsync(), "SnipWindow.DoTranslateImageAsync", typeof(SnipWindow));
        };
        _toolbar.PinClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoPinAsync(), "SnipWindow.DoPinAsync", typeof(SnipWindow));
        };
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
        {
            _annoCanvas.CommitInlineText();
            SafeFireAndForget.Run(() => DoConfirmAsync(), "SnipWindow.DoConfirmAsync", typeof(SnipWindow));
        };
        _toolbar.ScrollCaptureClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            OnScrollCaptureToggled(sender, e);
        };
        _toolbar.ScrollUpCaptureClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            OnScrollUpCaptureToggled(sender, e);
        };
        _toolbar.RecordGifClicked += (sender, e) =>
        {
            _annoCanvas.CommitInlineText();
            OnRecordGifToggled(sender, e);
        };
        _toolbar.ImageTransformRequested += (sender, kind) => ApplyImageTransform(kind);
        _toolbar.AspectRatioChanged += OnAspectRatioChanged;

        _root = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        _root.Children.Add(_screenshotImage);
        Canvas.SetLeft(_screenshotImage, _imageRect.IsEmpty ? 0 : _imageRect.X);
        Canvas.SetTop(_screenshotImage, _imageRect.IsEmpty ? 0 : _imageRect.Y);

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
        // Editing an existing image must not snap to desktop windows behind it.
        _windowCandidates = _imageRect.IsEmpty
            ? WindowSnapService.CaptureTopLevelWindows(IntPtr.Zero)
            : [];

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

        // Floating "1920 × 1080 · 16:9" label above the selection (physical
        // pixels); doubles as the locked-ratio hint before a selection exists.
        _selectionSizeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };
        _selectionSizeLabel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(232, 26, 26, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _selectionSizeText,
        };
        _root.Children.Add(_selectionSizeLabel);
        Panel.SetZIndex(_selectionSizeLabel, 31);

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

        // Pre-fill selection for full-screen / active-window; otherwise idle dim
        // until drag. The 5 DIP minimum guards against accidental
        // click-selections in a capture; an existing tiny image (e.g. a 4x4
        // icon) is a deliberate full-image selection and opens ready to edit.
        bool hasInitialSelection = request.InitialSelection is { Width: > 0, Height: > 0 }
            && (!_imageRect.IsEmpty
                || (request.InitialSelection.Value.Width >= 5 && request.InitialSelection.Value.Height >= 5));
        if (hasInitialSelection)
        {
            _selection = request.InitialSelection!.Value;
            _hasSelection = true;
        }

        UpdateSelectionVisuals();
    }

    public EditResult? Result { get; private set; }

    /// <summary>
    /// Current selection as a repeatable physical-pixel rect plus its monitor
    /// identity, for "repeat last selection". Null for image-edit sessions
    /// (the rect would not map to the desktop) and tiny/absent selections.
    /// Uses the live window DPI, so a DPI rescale mid-session stays exact.
    /// </summary>
    internal LastSelection? PhysicalSelectionInfo
    {
        get
        {
            if (!_imageRect.IsEmpty || !_hasSelection
                || _selection.Width < LastSelectionResolver.MinSize
                || _selection.Height < LastSelectionResolver.MinSize)
            {
                return null;
            }

            var physical = new Int32Rect(
                _physicalBounds.X + (int)Math.Round(_selection.X * _windowDpiScale),
                _physicalBounds.Y + (int)Math.Round(_selection.Y * _windowDpiScale),
                Math.Max(1, (int)Math.Round(_selection.Width * _windowDpiScale)),
                Math.Max(1, (int)Math.Round(_selection.Height * _windowDpiScale)));
            var center = new Point(
                physical.X + (physical.Width / 2.0),
                physical.Y + (physical.Height / 2.0));
            ScreenInfo? monitor = null;
            foreach (var candidate in _monitors)
            {
                if (candidate.Bounds.Contains(center))
                {
                    monitor = candidate;
                    break;
                }
            }

            monitor ??= _screen.DeviceName == Win32CaptureService.VirtualDesktopName ? null : _screen;
            return monitor == null
                ? new LastSelection(physical, string.Empty, _physicalBounds, _windowDpiScale)
                : new LastSelection(
                    physical,
                    monitor.DeviceName,
                    new Int32Rect(
                        (int)Math.Round(monitor.Bounds.X),
                        (int)Math.Round(monitor.Bounds.Y),
                        (int)Math.Round(monitor.Bounds.Width),
                        (int)Math.Round(monitor.Bounds.Height)),
                    monitor.DpiScale > 0 ? monitor.DpiScale : _windowDpiScale);
        }
    }

    /// <summary>Area a ratio-locked selection must stay inside (overlay or image rect).</summary>
    private Rect SelectionBounds
        => _imageRect.IsEmpty ? new Rect(0, 0, _logicalSize.Width, _logicalSize.Height) : _imageRect;

    /// <summary>
    /// Toolbar lock wins; otherwise holding Shift during a drag temporarily
    /// locks to 1:1 (the usual square-selection modifier).
    /// </summary>
    private AspectRatioMode EffectiveAspectRatio
        => _toolbar.AspectRatio != AspectRatioMode.Free
            ? _toolbar.AspectRatio
            : (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift
                ? AspectRatioMode.Square
                : AspectRatioMode.Free;

    /// <summary>Effective lock ratio value (custom included); 0 when free.</summary>
    private double EffectiveAspectRatioValue
        => _toolbar.AspectRatio != AspectRatioMode.Free
            ? _toolbar.AspectRatioValue
            : (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift
                ? 1.0
                : 0;

    private void OnAspectRatioChanged(object? sender, AspectRatioMode mode)
    {
        // The selection is about to shrink around its center; commit
        // any inline text first so the editor does not float over a
        // selection that no longer contains it.
        _annoCanvas.CommitInlineText();

        // Picking a ratio with a selection already up shrinks it to that
        // ratio around its center; a result below the minimum selection size
        // keeps the old rect (the lock still applies to the next drag/resize).
        if (mode != AspectRatioMode.Free && _hasSelection)
        {
            var adjusted = SelectionGeometry.AdjustExisting(_selection, _toolbar.AspectRatioValue, SelectionBounds);
            if (adjusted.Width >= LastSelectionResolver.MinSize
                && adjusted.Height >= LastSelectionResolver.MinSize)
            {
                _selection = adjusted;
            }
        }

        UpdateSelectionVisuals();
    }

    /// <summary>Refreshes the floating size / locked-ratio label.</summary>
    private void UpdateSelectionSizeLabel()
    {
        bool showSelection = (_hasSelection || _dragCreating)
            && _selection.Width >= 1 && _selection.Height >= 1;
        string labelText;
        if (showSelection)
        {
            int widthPx = Math.Max(1, (int)Math.Round(_selection.Width * _dpiScale));
            int heightPx = Math.Max(1, (int)Math.Round(_selection.Height * _dpiScale));
            var mode = EffectiveAspectRatio;
            labelText = mode == AspectRatioMode.Free
                ? string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{widthPx} × {heightPx}")
                : string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{widthPx} × {heightPx} · {(mode == AspectRatioMode.Square && _toolbar.AspectRatio == AspectRatioMode.Free ? "1:1" : _toolbar.CurrentAspectRatioLabel)}");
        }
        else if (_toolbar.AspectRatio != AspectRatioMode.Free)
        {
            labelText = Properties.Resources.aspect_locked_hint.Replace(
                "{0}",
                _toolbar.CurrentAspectRatioLabel,
                StringComparison.Ordinal);
        }
        else
        {
            _selectionSizeLabel.Visibility = Visibility.Collapsed;
            return;
        }

        bool textChanged = labelText != _lastSelectionSizeLabelText;
        if (textChanged)
        {
            _selectionSizeText.Text = labelText;
            _lastSelectionSizeLabelText = labelText;
        }

        _selectionSizeLabel.Visibility = Visibility.Visible;
        if (textChanged || _lastSelectionSizeLabelDpiScale != _windowDpiScale)
        {
            _selectionSizeLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _lastSelectionSizeLabelDpiScale = _windowDpiScale;
        }

        var size = _selectionSizeLabel.DesiredSize;
        double x;
        double y;
        if (showSelection)
        {
            x = Math.Clamp(_selection.X, 0, Math.Max(0, _logicalSize.Width - size.Width));
            y = _selection.Y - size.Height - 12;
            if (y < 0)
            {
                y = Math.Min(_selection.Bottom + 12, Math.Max(0, _logicalSize.Height - size.Height));
            }
        }
        else
        {
            x = Math.Max(0, (_logicalSize.Width - size.Width) / 2);
            y = 12;
        }

        Canvas.SetLeft(_selectionSizeLabel, x);
        Canvas.SetTop(_selectionSizeLabel, y);
    }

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
        if (Math.Abs(windowDpi - _windowDpiScale) > 0.0001)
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
        if (scale <= 0 || Math.Abs(scale - _windowDpiScale) < 0.0001)
        {
            return;
        }

        // The DIP space itself rescales by ratio; every DIP rect follows, and
        // source-pixels-per-DIP scales inversely so DIP→source mapping is
        // unchanged. For a capture _dpiScale == _windowDpiScale, so this
        // reduces to _dpiScale = scale exactly as before.
        double ratio = _windowDpiScale / scale;
        _windowDpiScale = scale;
        _dpiScale /= ratio;
        _logicalSize = new Size(_physicalBounds.Width / scale, _physicalBounds.Height / scale);
        Width = _logicalSize.Width;
        Height = _logicalSize.Height;
        if (_imageRect.IsEmpty)
        {
            _screenshotImage.Width = _logicalSize.Width;
            _screenshotImage.Height = _logicalSize.Height;
        }
        else
        {
            _imageRect = new Rect(_imageRect.X * ratio, _imageRect.Y * ratio, _imageRect.Width * ratio, _imageRect.Height * ratio);
            _screenshotImage.Width = _imageRect.Width;
            _screenshotImage.Height = _imageRect.Height;
            Canvas.SetLeft(_screenshotImage, _imageRect.X);
            Canvas.SetTop(_screenshotImage, _imageRect.Y);
            _annoCanvas.SourceOffset = new Point(-_imageRect.X, -_imageRect.Y);
        }

        _inputCatcher.Width = _logicalSize.Width;
        _inputCatcher.Height = _logicalSize.Height;
        _annoCanvas.Width = _logicalSize.Width;
        _annoCanvas.Height = _logicalSize.Height;
        _annoCanvas.SourceDpiScale = _dpiScale;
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
                (m.X - _physicalBounds.X) / _windowDpiScale,
                (m.Y - _physicalBounds.Y) / _windowDpiScale,
                m.Width / _windowDpiScale,
                m.Height / _windowDpiScale);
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

        // Any export still in flight is now stale: its late completion must
        // not write the clipboard/file or overwrite Result.
        _exportGuard.Invalidate();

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
            MonitorAreaFor(new Rect(dipPoint.X, dipPoint.Y, 1, 1)),
            _imageRect.IsEmpty ? default : new Point(_imageRect.X, _imageRect.Y));
    }

    private void CopySampledColorToClipboard(bool copyRgb)
    {
        _magnifier.CopySampledColorToClipboard(copyRgb);
    }
}
