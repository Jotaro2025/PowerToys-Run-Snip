// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Floating annotation toolbar with grouped tools, color/width pickers, and actions.
/// </summary>
public sealed class SnipToolbar : Border
{
    private static readonly Color Accent = Color.FromRgb(72, 210, 110);

    private static readonly Color[] Palette =
    {
        Color.FromRgb(238, 32, 77),
        Color.FromRgb(0, 122, 255),
        Color.FromRgb(52, 199, 89),
        Color.FromRgb(255, 149, 0),
        Color.FromRgb(255, 214, 10),
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(0, 0, 0),
    };

    private readonly Dictionary<string, ToolbarButton> _toolButtons = new();
    private readonly ToolbarButton _undoButton;
    private readonly ToolbarButton _redoButton;
    private readonly Dictionary<Color, ToolbarChip> _colorChips = new();
    private readonly Dictionary<double, ToolbarChip> _widthChips = new();
    private readonly List<double> _widthPresets = [2, 3, 5, 8];
    private readonly List<UIElement> _hiddenDuringScroll = new();
    private readonly ToolbarButton? _scrollButton;
    private readonly ToolbarButton? _recordButton;
    private readonly ToolbarButton? _scrollUpButton;
    private readonly ToolbarButton _cancelButton;
    private readonly ToolbarButton _confirmButton;
    private readonly ToolbarButton? _saveButton;
    private readonly TextBlock _fontSizeText;
    private readonly ToolbarChip _aspectChip;
    private readonly TextBlock _aspectChipText;
    private readonly WrapPanel _root;
    private StackPanel _colorPanel = null!;
    private ToolbarChip _customColorChip = null!;
    private Brush _customColorChipBackground = null!;
    private ToolbarChip _textBackgroundChip = null!;
    private TextBlock _textBackgroundChipText = null!;
    private List<Color> _recentColors = new();
    private string _tipCancelDefault = string.Empty;
    private string _tipDoneDefault = string.Empty;
    private string _tipSaveDefault = string.Empty;
    private bool _scrollTilesPending;
    private Size _lastConstrainedViewport;

    public SnipToolbar(EditRequest request)
    {
        ShowSaveButton = request.ShowSaveButton;
        EnableScrollCapture = request.EnableScrollCapture;
        EnableGifRecording = request.EnableGifRecording;
        CurrentStroke = request.DefaultStroke ?? Color.FromRgb(238, 32, 77);
        CurrentStrokeWidth = request.DefaultStrokeWidth;
        ActiveTool = request.InitialTool;
        _recentColors = new List<Color>(request.RecentColors);
        TextBackgroundEnabled = request.TextBackgroundEnabled;

        Background = new SolidColorBrush(Color.FromArgb(248, 26, 26, 29));
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(8, 6, 8, 6);
        BorderBrush = new SolidColorBrush(Color.FromArgb(40, 200, 200, 210));
        BorderThickness = new Thickness(0.5);

        // WrapPanel (not a single-row StackPanel): the full toolbar is
        // ~1100 DIP wide, wider than a small / high-DPI-scaled monitor.
        // ConstrainToViewport caps the width so groups wrap to extra rows
        // instead of running off-screen with Confirm/Cancel unreachable.
        var root = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _root = root;
        Child = root;

        var toolGroup = CreateGroup(out var tools);
        AddTool(tools, ToolIds.Select, ToolIcons.Select, Properties.Resources.tip_select);
        AddTool(tools, ToolIds.Rect, ToolIcons.Rect, Properties.Resources.tip_rect);
        AddTool(tools, ToolIds.Ellipse, ToolIcons.Ellipse, Properties.Resources.tip_ellipse);
        AddTool(tools, ToolIds.Arrow, ToolIcons.Arrow, Properties.Resources.tip_arrow);
        AddTool(tools, ToolIds.Line, ToolIcons.Line, Properties.Resources.tip_line);
        AddTool(tools, ToolIds.Pen, ToolIcons.Pen, Properties.Resources.tip_pen);
        AddTool(tools, ToolIds.Text, ToolIcons.Text, Properties.Resources.tip_text);
        AddTool(tools, ToolIds.Highlight, ToolIcons.Highlight, Properties.Resources.tip_highlight);
        AddTool(tools, ToolIds.Step, ToolIcons.Step, Properties.Resources.tip_step);
        AddTool(tools, ToolIds.Mosaic, ToolIcons.Mosaic, Properties.Resources.tip_mosaic);
        root.Children.Add(toolGroup);
        _hiddenDuringScroll.Add(toolGroup);

        var sepTools = Separator();
        root.Children.Add(sepTools);
        _hiddenDuringScroll.Add(sepTools);

        var colorGroup = CreateGroup(out var colors);
        _colorPanel = colors;
        RebuildColorChips();
        root.Children.Add(colorGroup);
        _hiddenDuringScroll.Add(colorGroup);

        var sepColors = Separator();
        root.Children.Add(sepColors);
        _hiddenDuringScroll.Add(sepColors);

        var widthGroup = CreateGroup(out var widths);
        AddWidthChips(widths);
        root.Children.Add(widthGroup);
        _hiddenDuringScroll.Add(widthGroup);

        var sepWidths = Separator();
        root.Children.Add(sepWidths);
        _hiddenDuringScroll.Add(sepWidths);

        // Text font size: A- / value / A+ stepping through the presets.
        // The size is captured onto each text annotation (and restyles a
        // selected one), so editor and export agree. Ctrl+= / Ctrl+- do
        // the same from the keyboard, including while typing.
        var fontGroup = CreateGroup(out var fontPanel);
        var fontSmaller = AddIcon(fontPanel, ToolIcons.Minus, Properties.Resources.tip_font_smaller);
        fontSmaller.Click += (sender, e) => FontSizeStepClicked?.Invoke(this, -1);
        _fontSizeText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(210, 210, 214)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            MinWidth = 34,
            TextAlignment = TextAlignment.Center,
        };
        fontPanel.Children.Add(_fontSizeText);
        var fontLarger = AddIcon(fontPanel, ToolIcons.Plus, Properties.Resources.tip_font_larger);
        fontLarger.Click += (sender, e) => FontSizeStepClicked?.Invoke(this, 1);
        root.Children.Add(fontGroup);
        _hiddenDuringScroll.Add(fontGroup);

        var sepFont = Separator();
        root.Children.Add(sepFont);
        _hiddenDuringScroll.Add(sepFont);

        // Aspect-ratio lock chip: click (or Enter/Space when focused)
        // cycles Free / 16:9 / 4:3 / 1:1 / custom. Text (not an icon)
        // so the current ratio is readable at a glance.
        _aspectChipText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(210, 210, 214)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _aspectChip = new ToolbarChip
        {
            MinWidth = 40,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(1, 0, 1, 0),
            Padding = new Thickness(6, 0, 6, 0),
            Child = _aspectChipText,

            // A cycle button, not a toggle: its name already carries
            // the current ratio, and a Toggle pattern would announce
            // a misleading on/off state (and Toggle() would cycle).
            IsToggle = false,
        };
        _aspectChip.Click += (sender, e) =>
            SetAspectRatio(SelectionGeometry.Next(AspectRatio));

        // Right-click (or Shift+Enter when focused, for keyboard users)
        // enters a custom width:height instead of cycling.
        _aspectChip.SecondaryClick += (sender, e) => PromptCustomAspectRatio();
        _aspectChip.MouseRightButtonDown += (sender, e) =>
        {
            PromptCustomAspectRatio();
            e.Handled = true;
        };
        var aspectGroup = CreateGroup(out var aspectPanel);
        aspectPanel.Children.Add(_aspectChip);
        root.Children.Add(aspectGroup);
        _hiddenDuringScroll.Add(aspectGroup);

        var sepAspect = Separator();
        root.Children.Add(sepAspect);
        _hiddenDuringScroll.Add(sepAspect);

        var actionGroup = CreateGroup(out var actions);
        _undoButton = AddIcon(actions, ToolIcons.Undo, Properties.Resources.tip_undo);
        _undoButton.IsEnabled = false;
        _undoButton.Opacity = 0.38;
        _undoButton.Click += (sender, e) => UndoClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(_undoButton);

        _redoButton = AddIcon(actions, ToolIcons.Redo, Properties.Resources.tip_redo);
        _redoButton.IsEnabled = false;
        _redoButton.Opacity = 0.38;
        _redoButton.Click += (sender, e) => RedoClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(_redoButton);

        var ocrBtn = AddIcon(actions, ToolIcons.Ocr, Properties.Resources.tip_ocr);
        ocrBtn.Click += (sender, e) => ExtractTextClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(ocrBtn);
        var qrBtn = AddIcon(actions, ToolIcons.QrCode, Properties.Resources.toolbar_scan_qr);
        qrBtn.Click += (sender, e) => ScanQrClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(qrBtn);
        var trBtn = AddIcon(actions, ToolIcons.Translate, Properties.Resources.tip_translate);
        trBtn.Click += (sender, e) => TranslateImageClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(trBtn);
        var pinBtn = AddIcon(actions, ToolIcons.Pin, Properties.Resources.tip_pin);
        pinBtn.Click += (sender, e) => PinClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(pinBtn);
        var helpBtn = AddIcon(actions, ToolIcons.Help, Properties.Resources.tip_help);
        helpBtn.Click += (sender, e) => HelpClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(helpBtn);

        _tipSaveDefault = Properties.Resources.tip_save;
        if (ShowSaveButton)
        {
            _saveButton = AddIcon(actions, ToolIcons.Save, _tipSaveDefault);
            _saveButton.Click += (sender, e) => SaveClicked?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _saveButton = null;
        }

        _tipCancelDefault = Properties.Resources.tip_cancel;
        _cancelButton = AddIcon(actions, ToolIcons.Cancel, _tipCancelDefault);
        _cancelButton.Click += (sender, e) => CancelClicked?.Invoke(this, EventArgs.Empty);

        _tipDoneDefault = Properties.Resources.tip_done;
        _confirmButton = AddIcon(actions, ToolIcons.Done, _tipDoneDefault);
        _confirmButton.IsAccent = true;
        _confirmButton.Click += (sender, e) => ConfirmClicked?.Invoke(this, EventArgs.Empty);
        root.Children.Add(actionGroup);

        if (EnableScrollCapture)
        {
            var sepScroll = Separator();
            root.Children.Add(sepScroll);

            var scrollGroup = CreateGroup(out var scrollActions);
            _scrollButton = AddIcon(scrollActions, ToolIcons.ScrollCapture, Properties.Resources.tip_scroll);
            _scrollButton.IsToggle = true;
            _scrollButton.Click += (sender, e) => ScrollCaptureClicked?.Invoke(this, EventArgs.Empty);
            _scrollUpButton = AddIcon(scrollActions, ToolIcons.ScrollCaptureUp, Properties.Resources.tip_scroll_up);
            _scrollUpButton.IsToggle = true;
            _scrollUpButton.Click += (sender, e) => ScrollUpCaptureClicked?.Invoke(this, EventArgs.Empty);
            root.Children.Add(scrollGroup);
        }
        else
        {
            _scrollButton = null;
            _scrollUpButton = null;
        }

        if (request.EnableGifRecording)
        {
            var recordGroup = CreateGroup(out var recordActions);
            _recordButton = AddIcon(recordActions, ToolIcons.Record, Properties.Resources.tip_record_gif);
            _recordButton.IsToggle = true;
            _recordButton.Click += (sender, e) => RecordGifClicked?.Invoke(this, EventArgs.Empty);
            root.Children.Add(recordGroup);
        }
        else
        {
            _recordButton = null;
        }

        UpdateActiveTool();
        UpdateMosaicToolTip();
        UpdateColorChips();
        UpdateWidthChips();
        UpdateAspectChip();
        SetFontSize(TextFontSizes.Default);
    }

    public event EventHandler? RecordGifClicked;

    public event EventHandler<string>? ToolChanged;

    public event EventHandler? UndoClicked;

    public event EventHandler? RedoClicked;

    public event EventHandler? SaveClicked;

    public event EventHandler? ExtractTextClicked;

    public event EventHandler? ScanQrClicked;

    public event EventHandler? TranslateImageClicked;

    public event EventHandler? PinClicked;

    public event EventHandler? HelpClicked;

    /// <summary>Raised by the A- / A+ buttons; argument is the preset step (-1 / +1).</summary>
    public event EventHandler<int>? FontSizeStepClicked;

    public event EventHandler? CancelClicked;

    public event EventHandler? ConfirmClicked;

    public event EventHandler? ScrollCaptureClicked;

    /// <summary>Start (or stop) a scroll capture that scrolls content upward.</summary>
    public event EventHandler? ScrollUpCaptureClicked;

    public event EventHandler<Color>? ColorChanged;

    /// <summary>Raised after the user picks a color in the custom color picker (for recent-color persistence).</summary>
    public event EventHandler<Color>? CustomColorPicked;

    /// <summary>Raised when the text-background chip toggles.</summary>
    public event EventHandler<bool>? TextBackgroundToggled;

    public event EventHandler<double>? StrokeWidthChanged;

    public event EventHandler<MosaicEffectKind>? MosaicEffectChanged;

    /// <summary>Raised when the aspect-ratio chip cycles to a new mode.</summary>
    public event EventHandler<AspectRatioMode>? AspectRatioChanged;

    /// <summary>Current fixed aspect-ratio lock for selection drag/resize.</summary>
    public AspectRatioMode AspectRatio { get; private set; } = AspectRatioMode.Free;

    /// <summary>User-entered custom ratio value (session-only; 21:9 until changed).</summary>
    public double CustomAspectRatio { get; private set; } = 21.0 / 9.0;

    /// <summary>Normalized label for <see cref="CustomAspectRatio"/> ("21:9").</summary>
    public string CustomAspectRatioLabel { get; private set; } = "21:9";

    /// <summary>Effective lock ratio value; 0 when free.</summary>
    public double AspectRatioValue => SelectionGeometry.Ratio(AspectRatio, CustomAspectRatio);

    /// <summary>Display label for a mode ("Free" is localized; ratios are not).</summary>
    public static string AspectRatioLabel(AspectRatioMode mode) => mode switch
    {
        AspectRatioMode.SixteenNine => "16:9",
        AspectRatioMode.FourThree => "4:3",
        AspectRatioMode.Square => "1:1",
        AspectRatioMode.Custom => "21:9",
        _ => Properties.Resources.aspect_free,
    };

    /// <summary>Display label for the current lock, custom value included.</summary>
    public string CurrentAspectRatioLabel => AspectRatio == AspectRatioMode.Custom
        ? CustomAspectRatioLabel
        : AspectRatioLabel(AspectRatio);

    /// <summary>Sets the lock mode (chip click / R key), refreshing the chip.</summary>
    public void SetAspectRatio(AspectRatioMode mode)
    {
        AspectRatio = mode;
        UpdateAspectChip();
        AspectRatioChanged?.Invoke(this, mode);
    }

    /// <summary>Applies a user-entered custom width:height and locks to it.</summary>
    public void SetCustomAspectRatio(double ratio, string label)
    {
        if (!SelectionGeometry.IsValidRatio(ratio) || string.IsNullOrWhiteSpace(label))
        {
            return;
        }

        CustomAspectRatio = ratio;
        CustomAspectRatioLabel = label;
        SetAspectRatio(AspectRatioMode.Custom);
    }

    /// <summary>
    /// True when a mouse event's original source is the aspect chip.
    /// The overlay window's tunnel-phase right-click handler (right-click
    /// = cancel) runs before the chip's own handler, so it must exempt
    /// the chip or the custom-ratio prompt can never open.
    /// </summary>
    internal bool IsAspectChipSource(object? source)
        => source is DependencyObject element && IsWithin(element, _aspectChip);

    private static bool IsWithin(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element;
             current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void PromptCustomAspectRatio()
    {
        var owner = Window.GetWindow(this);

        // Anchor the dialog at the chip: CenterOwner on a fullscreen
        // multi-monitor overlay lands on a bezel or the wrong monitor.
        Point? anchor = null;
        if (owner != null)
        {
            var chipCenter = _aspectChip.TranslatePoint(
                new Point(_aspectChip.ActualWidth / 2, _aspectChip.ActualHeight / 2),
                owner);
            anchor = new Point(owner.Left + chipCenter.X, owner.Top + chipCenter.Y);
        }

        var dialog = new CustomAspectRatioDialog(CustomAspectRatioLabel, anchor)
        {
            Owner = owner,
        };
        if (dialog.ShowDialog() == true)
        {
            SetCustomAspectRatio(dialog.Ratio, dialog.RatioLabel);
        }
    }

    private void UpdateAspectChip()
    {
        string label = CurrentAspectRatioLabel;
        _aspectChipText.Text = label;
        _aspectChip.ToolTip = Properties.Resources.tip_aspect_ratio
            .Replace("{0}", label, StringComparison.Ordinal);
        AutomationProperties.SetName(_aspectChip, (string)_aspectChip.ToolTip);
        bool locked = AspectRatio != AspectRatioMode.Free;
        _aspectChip.IsChecked = locked;
        _aspectChip.SetChrome(
            locked
                ? new SolidColorBrush(Color.FromArgb(52, 72, 210, 110))
                : Brushes.Transparent,
            new SolidColorBrush(locked
                ? Color.FromArgb(160, 72, 210, 110)
                : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
        _aspectChipText.Foreground = new SolidColorBrush(locked
            ? Color.FromRgb(230, 255, 236)
            : Color.FromRgb(210, 210, 214));
    }

    public string ActiveTool { get; private set; }

    public bool ShowSaveButton { get; }

    public bool EnableScrollCapture { get; }

    /// <summary>Whether GIF recording is offered (record button + Shift+R).</summary>
    public bool EnableGifRecording { get; }

    public Color CurrentStroke { get; private set; }

    /// <summary>Whether new text annotations get a rounded background (toolbar chip).</summary>
    public bool TextBackgroundEnabled { get; private set; }

    /// <summary>Refreshes the recent-color chips (most recent first).</summary>
    public void SetRecentColors(IReadOnlyList<Color> colors)
    {
        _recentColors = new List<Color>(colors);
        RebuildColorChips();
        UpdateColorChips();
    }

    public double CurrentStrokeWidth { get; private set; }

    /// <summary>Font size shown between the A- / A+ buttons (display only; the canvas owns the value).</summary>
    public double CurrentFontSize { get; private set; } = TextFontSizes.Default;

    /// <summary>Updates the font-size display (canvas is the source of truth).</summary>
    public void SetFontSize(double size)
    {
        CurrentFontSize = TextFontSizes.Clamp(size);
        string label = ((int)Math.Round(CurrentFontSize)).ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        _fontSizeText.Text = "A " + label;
        AutomationProperties.SetName(
            _fontSizeText,
            Properties.Resources.font_size_label.Replace("{0}", label, StringComparison.Ordinal));
    }

    /// <summary>Selects a preset palette color by index (Shift+1…7); out-of-range is ignored.</summary>
    public void SelectColorByIndex(int index)
    {
        if (index < 0 || index >= Palette.Length)
        {
            return;
        }

        CurrentStroke = Palette[index];
        UpdateColorChips();
        ColorChanged?.Invoke(this, CurrentStroke);
    }

    /// <summary>Opens the custom color picker (Shift+8 / custom chip).</summary>
    public void OpenCustomColorPicker() => OpenColorPicker();

    /// <summary>Toggles the text-background chip (Shift+T / chip click).</summary>
    public void ToggleTextBackground()
    {
        TextBackgroundEnabled = !TextBackgroundEnabled;
        UpdateTextBackgroundChip();
        TextBackgroundToggled?.Invoke(this, TextBackgroundEnabled);
    }

    /// <summary>
    /// Cycles the stroke width through the presets ([ / ] keys), wrapping
    /// at the ends; a non-preset current width steps to the nearest
    /// preset in that direction.
    /// </summary>
    public void CycleStrokeWidth(int steps)
    {
        if (steps == 0 || _widthPresets.Count == 0)
        {
            return;
        }

        // Honor the step magnitude (callers pass ±1 today, but the
        // parameter promises more); one event for the whole move.
        // The loop must run the full clamped count: capping it at
        // 2×presets made CycleStrokeWidth(9) move 8 steps (no net
        // change) instead of 9 (one preset on).
        steps = Math.Clamp(steps, -16, 16);
        double next = CurrentStrokeWidth;
        int direction = steps > 0 ? 1 : -1;
        for (int i = 0, count = Math.Abs(steps); i < count; i++)
        {
            if (direction > 0)
            {
                double candidate = _widthPresets[0];
                foreach (double preset in _widthPresets)
                {
                    if (preset > next + 0.01)
                    {
                        candidate = preset;
                        break;
                    }
                }

                next = candidate;
            }
            else
            {
                double candidate = _widthPresets[_widthPresets.Count - 1];
                for (int j = _widthPresets.Count - 1; j >= 0; j--)
                {
                    if (_widthPresets[j] < next - 0.01)
                    {
                        candidate = _widthPresets[j];
                        break;
                    }
                }

                next = candidate;
            }
        }

        CurrentStrokeWidth = next;
        UpdateWidthChips();
        StrokeWidthChanged?.Invoke(this, next);
    }

    public MosaicEffectKind CurrentMosaicEffect { get; private set; } = MosaicEffectKind.Pixelate;

    /// <summary>
    /// Fits the toolbar into <paramref name="viewport"/> (the monitor area
    /// in DIP): groups wrap to additional rows at the viewport width, and
    /// if even the wrapped toolbar is taller than the viewport (or a
    /// single group is wider than it), the whole toolbar scales down.
    /// Call before measuring/positioning. An invalid viewport resets to
    /// the natural single-row size.
    /// </summary>
    internal void ConstrainToViewport(Size viewport)
    {
        // Selection drags call this on every mouse move with the same
        // viewport and unchanged toolbar content; re-measuring dozens of
        // buttons per frame is pure waste. Any content change that could
        // alter the desired size (visibility, text, children) invalidates
        // measure through WPF layout, which re-arms this path automatically.
        if (viewport == _lastConstrainedViewport && IsMeasureValid)
        {
            return;
        }

        _lastConstrainedViewport = viewport;
        LayoutTransform = null;
        if (!double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height)
            || viewport.Width <= 0 || viewport.Height <= 0)
        {
            _root.MaxWidth = double.PositiveInfinity;
            InvalidateMeasure();
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return;
        }

        double availableWidth = Math.Max(160, viewport.Width - 16);
        double availableHeight = Math.Max(80, viewport.Height - 16);

        // Minus this Border's horizontal padding/border, so the wrapped
        // toolbar's total width stays inside the available width.
        _root.MaxWidth = Math.Max(144, availableWidth - 17);
        InvalidateMeasure();
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double scale = ComputeFitScale(DesiredSize, new Size(availableWidth, availableHeight));
        if (scale < 0.999)
        {
            LayoutTransform = new ScaleTransform(scale, scale);
            InvalidateMeasure();
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
    }

    /// <summary>
    /// Uniform scale that fits <paramref name="desired"/> inside
    /// <paramref name="available"/>, never above 1 and never below 0.35
    /// (below that the buttons stop being usable targets; a slight
    /// overflow on a postage-stamp viewport beats an unreadable toolbar).
    /// </summary>
    internal static double ComputeFitScale(Size desired, Size available)
    {
        if (!double.IsFinite(desired.Width) || !double.IsFinite(desired.Height)
            || desired.Width <= 0 || desired.Height <= 0
            || available.Width <= 0 || available.Height <= 0)
        {
            return 1.0;
        }

        double scale = Math.Min(available.Width / desired.Width, available.Height / desired.Height);
        return Math.Clamp(scale, 0.35, 1.0);
    }

    public void NotifyHistory(int undoCount, int redoCount)
    {
        _undoButton.IsEnabled = undoCount > 0;
        _undoButton.Opacity = undoCount > 0 ? 1.0 : 0.38;
        _redoButton.IsEnabled = redoCount > 0;
        _redoButton.Opacity = redoCount > 0 ? 1.0 : 0.38;
    }

    internal void SetGifState(bool recording, bool saving)
    {
        if (_recordButton == null)
        {
            return;
        }

        _recordButton.IsEnabled = !saving;
        _recordButton.IsAccent = recording;
        _recordButton.IsChecked = recording;
        _recordButton.ToolTip = saving
            ? Properties.Resources.gif_encoding
            : recording ? Properties.Resources.gif_recording_stop : Properties.Resources.tip_record_gif;
    }

    public void SetActiveTool(string id)
    {
        if (ActiveTool == id)
        {
            if (id == ToolIds.Mosaic)
            {
                CurrentMosaicEffect = CurrentMosaicEffect switch
                {
                    MosaicEffectKind.Pixelate => MosaicEffectKind.GaussianBlur,
                    MosaicEffectKind.GaussianBlur => MosaicEffectKind.SolidRedact,
                    _ => MosaicEffectKind.Pixelate,
                };
                UpdateMosaicToolTip();
                MosaicEffectChanged?.Invoke(this, CurrentMosaicEffect);
            }

            return;
        }

        ActiveTool = id;
        UpdateActiveTool();
        UpdateMosaicToolTip();
        ToolChanged?.Invoke(this, id);
    }

    private void UpdateMosaicToolTip()
    {
        if (_toolButtons.TryGetValue(ToolIds.Mosaic, out var button))
        {
            button.ToolTip = CurrentMosaicEffect switch
            {
                MosaicEffectKind.GaussianBlur => Properties.Resources.mosaic_effect_blur,
                MosaicEffectKind.SolidRedact => Properties.Resources.mosaic_effect_redact,
                _ => Properties.Resources.mosaic_effect_pixelate,
            };
        }
    }

    /// <summary>Hide annotation tools while scroll capture is running; toggle scroll tip.</summary>
    public void SetScrollCaptureActive(bool active, bool scrollUp = false)
    {
        // Collapsing the group that holds keyboard focus drops focus
        // nowhere (the next Enter then finishes the capture instead
        // of activating anything deliberate); park it on the active
        // scroll button, whose Space stops the capture.
        bool focusWillHide = active
            && Keyboard.FocusedElement is DependencyObject focused
            && _hiddenDuringScroll.Any(hidden => IsWithin(focused, hidden));

        foreach (var c in _hiddenDuringScroll)
        {
            c.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        }

        if (focusWillHide)
        {
            var target = scrollUp ? _scrollUpButton : _scrollButton;
            if (target == null || !target.Focus())
            {
                _confirmButton.Focus();
            }
        }

        if (_scrollButton != null)
        {
            _scrollButton.IsActive = active && !scrollUp;
            _scrollButton.ToolTip = active
                ? Properties.Resources.tip_scroll_stop
                : Properties.Resources.tip_scroll;
        }

        if (_scrollUpButton != null)
        {
            _scrollUpButton.IsActive = active && scrollUp;
            _scrollUpButton.ToolTip = active
                ? Properties.Resources.tip_scroll_stop
                : Properties.Resources.tip_scroll_up;
        }

        if (active)
        {
            _cancelButton.ToolTip = Properties.Resources.tip_scroll_cancel;
            _confirmButton.ToolTip = Properties.Resources.tip_scroll_done;
            if (_saveButton != null)
            {
                _saveButton.ToolTip = Properties.Resources.tip_scroll_save;
            }
        }
        else if (!_scrollTilesPending)
        {
            _cancelButton.ToolTip = _tipCancelDefault;
            _confirmButton.ToolTip = _tipDoneDefault;
            if (_saveButton != null)
            {
                _saveButton.ToolTip = _tipSaveDefault;
            }
        }
    }

    /// <summary>
    /// After stop (tiles kept for stitch): Esc discards frames only; Done/Save still stitch.
    /// </summary>
    public void SetScrollTilesPending(bool pending)
    {
        _scrollTilesPending = pending;
        if (pending)
        {
            _cancelButton.ToolTip = Properties.Resources.tip_scroll_discard;
            _confirmButton.ToolTip = Properties.Resources.tip_scroll_done;
            if (_saveButton != null)
            {
                _saveButton.ToolTip = Properties.Resources.tip_scroll_save;
            }
        }
        else
        {
            _cancelButton.ToolTip = _tipCancelDefault;
            _confirmButton.ToolTip = _tipDoneDefault;
            if (_saveButton != null)
            {
                _saveButton.ToolTip = _tipSaveDefault;
            }
        }
    }

    private static Border CreateGroup(out StackPanel inner)
    {
        inner = new StackPanel { Orientation = Orientation.Horizontal };
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 20, 20, 22)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3, 2, 3, 2),
            BorderBrush = new SolidColorBrush(Color.FromArgb(30, 200, 200, 210)),
            BorderThickness = new Thickness(0.5),
            Child = inner,
        };
    }

    private static Border Separator() => new()
    {
        Width = 1,
        Height = 22,
        Margin = new Thickness(2, 0, 2, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.FromArgb(40, 200, 200, 210)),
    };

    private void AddTool(Panel panel, string id, string geom, string tip)
    {
        var b = new ToolbarButton();
        b.IsToggle = true;
        b.Geometry = geom;
        b.ToolTip = tip;
        b.Margin = new Thickness(1, 0, 1, 0);
        b.Click += (sender, e) => SetActiveTool(id);
        _toolButtons[id] = b;
        panel.Children.Add(b);
    }

    private ToolbarButton AddIcon(Panel panel, string geom, string tip)
    {
        var b = new ToolbarButton();
        b.Geometry = geom;
        b.ToolTip = tip;
        b.Margin = new Thickness(1, 0, 1, 0);
        panel.Children.Add(b);
        return b;
    }

    /// <summary>
    /// (Re)builds the color row: preset palette, up to four recent custom
    /// colors, the custom-color picker chip, and the text-background toggle.
    /// </summary>
    private void RebuildColorChips()
    {
        // Rebuilding drops the focused chip from the tree (recent-color
        // refresh after picking a custom color); remember which chip
        // had focus so it can be restored to its replacement — always
        // landing on the custom-color chip yanked keyboard users away
        // from the color/background chip they were actually on.
        var focusedChip = _colorPanel.Children
            .OfType<ToolbarChip>()
            .FirstOrDefault(chip => chip.IsKeyboardFocused);
        bool focusWasTextBackground = focusedChip != null && ReferenceEquals(focusedChip, _textBackgroundChip);
        Color? focusWasColor = focusedChip?.Tag is Color tag ? tag : null;
        _colorPanel.Children.Clear();
        _colorChips.Clear();

        foreach (var c in Palette)
        {
            AddColorChip(c);
        }

        int shown = 0;
        foreach (var c in _recentColors)
        {
            if (shown >= 4 || _colorChips.ContainsKey(c))
            {
                continue;
            }

            AddColorChip(c);
            shown++;
        }

        _customColorChipBackground = new LinearGradientBrush(
            Color.FromRgb(238, 32, 77),
            Color.FromRgb(0, 122, 255),
            new Point(0, 0),
            new Point(1, 1));
        _customColorChip = new ToolbarChip
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(3, 0, 1, 0),
            ToolTip = Properties.Resources.tip_custom_color,

            // Opens the picker; not an on/off state (see aspect chip).
            IsToggle = false,
            Child = new TextBlock
            {
                Text = "+",
                Foreground = Brushes.White,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            },
        };
        _customColorChip.Click += (sender, e) => OpenColorPicker();
        AutomationProperties.SetName(_customColorChip, Properties.Resources.tip_custom_color);
        _colorPanel.Children.Add(_customColorChip);

        _textBackgroundChipText = new TextBlock
        {
            Text = "T",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _textBackgroundChip = new ToolbarChip
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(5, 0, 1, 0),
            ToolTip = Properties.Resources.tip_text_background,
            Child = _textBackgroundChipText,
        };
        AutomationProperties.SetName(_textBackgroundChip, Properties.Resources.tip_text_background);
        _textBackgroundChip.Click += (sender, e) => ToggleTextBackground();
        _colorPanel.Children.Add(_textBackgroundChip);
        UpdateTextBackgroundChip();
        UpdateColorChips();
        if (focusedChip != null)
        {
            var restore = focusWasTextBackground
                ? _textBackgroundChip
                : focusWasColor is Color color && _colorChips.TryGetValue(color, out var sameColor)
                    ? sameColor
                    : _customColorChip;
            restore.Focus();
        }
    }

    private void AddColorChip(Color c)
    {
        var chip = new ToolbarChip
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(1, 0, 1, 0),
            Tag = c,
            ToolTip = SnipSettings.FormatColorHex(c),
        };
        int paletteIndex = Array.IndexOf(Palette, c);
        string chipName = paletteIndex >= 0
            ? Properties.Resources.color_chip_name
                .Replace("{0}", SnipSettings.FormatColorHex(c), StringComparison.Ordinal)
                .Replace(
                    "{1}",
                    (paletteIndex + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)
            : Properties.Resources.color_chip_name_recent
                .Replace("{0}", SnipSettings.FormatColorHex(c), StringComparison.Ordinal);
        AutomationProperties.SetName(chip, chipName);
        chip.MouseEnter += (sender, e) =>
        {
            if (c != CurrentStroke)
            {
                chip.SetChrome(
                    new SolidColorBrush(c),
                    new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)),
                    new Thickness(1.5));
            }
        };
        chip.MouseLeave += (sender, e) => UpdateColorChipBorder(chip, c);
        chip.Click += (sender, e) =>
        {
            CurrentStroke = c;
            UpdateColorChips();
            ColorChanged?.Invoke(this, c);
        };
        UpdateColorChipBorder(chip, c);
        _colorChips[c] = chip;
        _colorPanel.Children.Add(chip);
    }

    private void OpenColorPicker()
    {
        var picker = new ColorPickerWindow(CurrentStroke, _recentColors, Palette)
        {
            Owner = Window.GetWindow(this),
        };
        if (picker.ShowDialog() == true)
        {
            CurrentStroke = picker.SelectedColor;
            CustomColorPicked?.Invoke(this, picker.SelectedColor);
            UpdateColorChips();
            ColorChanged?.Invoke(this, picker.SelectedColor);
        }
    }

    private void UpdateTextBackgroundChip()
    {
        if (_textBackgroundChip == null)
        {
            return;
        }

        _textBackgroundChip.IsChecked = TextBackgroundEnabled;
        _textBackgroundChip.SetChrome(
            TextBackgroundEnabled
                ? new SolidColorBrush(Color.FromArgb(200, 30, 30, 34))
                : Brushes.Transparent,
            new SolidColorBrush(TextBackgroundEnabled
                ? Color.FromArgb(200, 72, 210, 110)
                : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
        _textBackgroundChipText.Foreground = new SolidColorBrush(TextBackgroundEnabled
            ? Colors.White
            : Color.FromRgb(170, 170, 176));
    }

    private void AddWidthChips(StackPanel row)
    {
        for (int i = 0; i < _widthPresets.Count; i++)
        {
            var w = _widthPresets[i];
            var size = 5 + (i * 2);
            var chip = new ToolbarChip
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(1, 0, 1, 0),
                Tag = w,
                Child = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                },
            };
            string widthLabel = Properties.Resources.width_chip_name.Replace(
                "{0}",
                w.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
            chip.ToolTip = widthLabel;
            AutomationProperties.SetName(chip, widthLabel);
            chip.MouseEnter += (sender, e) =>
            {
                if (Math.Abs(w - CurrentStrokeWidth) >= 0.01)
                {
                    chip.SetChrome(
                        new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                        new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
                        new Thickness(1));
                }
            };
            chip.MouseLeave += (sender, e) => UpdateWidthChip(chip, w);
            chip.Click += (sender, e) =>
            {
                CurrentStrokeWidth = w;
                UpdateWidthChips();
                StrokeWidthChanged?.Invoke(this, w);
            };
            UpdateWidthChip(chip, w);
            _widthChips[w] = chip;
            row.Children.Add(chip);
        }
    }

    private void UpdateActiveTool()
    {
        foreach (var (k, b) in _toolButtons)
        {
            b.IsActive = k == ActiveTool;
        }
    }

    private void UpdateColorChips()
    {
        foreach (var (c, chip) in _colorChips)
        {
            UpdateColorChipBorder(chip, c);
        }

        if (_customColorChip != null)
        {
            bool customActive = !_colorChips.ContainsKey(CurrentStroke);
            _customColorChip.IsChecked = customActive;
            _customColorChip.SetChrome(
                _customColorChipBackground,
                new SolidColorBrush(customActive
                    ? Accent
                    : Color.FromArgb(80, 255, 255, 255)),
                new Thickness(customActive ? 2.5 : 1.5));
        }
    }

    private void UpdateColorChipBorder(ToolbarChip chip, Color c)
    {
        var active = c == CurrentStroke;
        chip.IsChecked = active;
        chip.SetChrome(
            new SolidColorBrush(c),
            new SolidColorBrush(active ? Accent : Color.FromArgb(80, 255, 255, 255)),
            new Thickness(active ? 2.5 : 1.5));
    }

    private void UpdateWidthChips()
    {
        foreach (var (w, chip) in _widthChips)
        {
            UpdateWidthChip(chip, w);
        }
    }

    private void UpdateWidthChip(ToolbarChip chip, double w)
    {
        var active = Math.Abs(w - CurrentStrokeWidth) < 0.01;
        chip.IsChecked = active;
        chip.SetChrome(
            active
                ? new SolidColorBrush(Color.FromArgb(52, 72, 210, 110))
                : Brushes.Transparent,
            new SolidColorBrush(active
                ? Color.FromArgb(160, 72, 210, 110)
                : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
    }
}
