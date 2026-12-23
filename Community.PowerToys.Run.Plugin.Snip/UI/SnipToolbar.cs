// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Windows;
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
    private readonly Dictionary<Color, Border> _colorChips = new();
    private readonly Dictionary<double, Border> _widthChips = new();
    private readonly List<double> _widthPresets = [2, 3, 5, 8];
    private readonly List<UIElement> _hiddenDuringScroll = new();
    private readonly ToolbarButton? _scrollButton;
    private readonly ToolbarButton? _recordButton;
    private readonly ToolbarButton? _scrollUpButton;
    private readonly ToolbarButton _cancelButton;
    private readonly ToolbarButton _confirmButton;
    private readonly ToolbarButton? _saveButton;
    private readonly Border _aspectChip;
    private readonly TextBlock _aspectChipText;
    private readonly WrapPanel _root;
    private StackPanel _colorPanel = null!;
    private Border _customColorChip = null!;
    private Border _textBackgroundChip = null!;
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

        // Aspect-ratio lock chip: click cycles Free / 16:9 / 4:3 / 1:1.
        // Text (not an icon) so the current ratio is readable at a glance.
        _aspectChipText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(210, 210, 214)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _aspectChip = new Border
        {
            MinWidth = 40,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Margin = new Thickness(1, 0, 1, 0),
            Padding = new Thickness(6, 0, 6, 0),
            Child = _aspectChipText,
        };
        _aspectChip.MouseLeftButtonDown += (sender, e) =>
        {
            SetAspectRatio(SelectionGeometry.Next(AspectRatio));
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
            _scrollButton.Click += (sender, e) => ScrollCaptureClicked?.Invoke(this, EventArgs.Empty);
            _scrollUpButton = AddIcon(scrollActions, ToolIcons.ScrollCaptureUp, Properties.Resources.tip_scroll_up);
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

    /// <summary>Display label for a mode ("Free" is localized; ratios are not).</summary>
    public static string AspectRatioLabel(AspectRatioMode mode) => mode switch
    {
        AspectRatioMode.SixteenNine => "16:9",
        AspectRatioMode.FourThree => "4:3",
        AspectRatioMode.Square => "1:1",
        _ => Properties.Resources.aspect_free,
    };

    /// <summary>Sets the lock mode (chip click / R key), refreshing the chip.</summary>
    public void SetAspectRatio(AspectRatioMode mode)
    {
        AspectRatio = mode;
        UpdateAspectChip();
        AspectRatioChanged?.Invoke(this, mode);
    }

    private void UpdateAspectChip()
    {
        string label = AspectRatioLabel(AspectRatio);
        _aspectChipText.Text = label;
        _aspectChip.ToolTip = Properties.Resources.tip_aspect_ratio
            .Replace("{0}", label, StringComparison.Ordinal);
        bool locked = AspectRatio != AspectRatioMode.Free;
        _aspectChip.Background = locked
            ? new SolidColorBrush(Color.FromArgb(52, 72, 210, 110))
            : Brushes.Transparent;
        _aspectChip.BorderBrush = new SolidColorBrush(locked
            ? Color.FromArgb(160, 72, 210, 110)
            : Color.FromArgb(48, 255, 255, 255));
        _aspectChipText.Foreground = new SolidColorBrush(locked
            ? Color.FromRgb(230, 255, 236)
            : Color.FromRgb(210, 210, 214));
    }

    public string ActiveTool { get; private set; }

    public bool ShowSaveButton { get; }

    public bool EnableScrollCapture { get; }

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
        foreach (var c in _hiddenDuringScroll)
        {
            c.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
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

        _customColorChip = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new LinearGradientBrush(
                Color.FromRgb(238, 32, 77),
                Color.FromRgb(0, 122, 255),
                new Point(0, 0),
                new Point(1, 1)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.Hand,
            Margin = new Thickness(3, 0, 1, 0),
            ToolTip = Properties.Resources.tip_custom_color,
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
        _customColorChip.MouseLeftButtonDown += (sender, e) =>
        {
            OpenColorPicker();
            e.Handled = true;
        };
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
        _textBackgroundChip = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Margin = new Thickness(5, 0, 1, 0),
            ToolTip = Properties.Resources.tip_text_background,
            Child = _textBackgroundChipText,
        };
        _textBackgroundChip.MouseLeftButtonDown += (sender, e) =>
        {
            TextBackgroundEnabled = !TextBackgroundEnabled;
            UpdateTextBackgroundChip();
            TextBackgroundToggled?.Invoke(this, TextBackgroundEnabled);
            e.Handled = true;
        };
        _colorPanel.Children.Add(_textBackgroundChip);
        UpdateTextBackgroundChip();
    }

    private void AddColorChip(Color c)
    {
        var chip = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(c),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.Hand,
            Margin = new Thickness(1, 0, 1, 0),
            Tag = c,
            ToolTip = SnipSettings.FormatColorHex(c),
        };
        chip.MouseEnter += (sender, e) => chip.BorderBrush = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255));
        chip.MouseLeave += (sender, e) => UpdateColorChipBorder(chip, c);
        chip.MouseLeftButtonDown += (sender, e) =>
        {
            CurrentStroke = c;
            UpdateColorChips();
            ColorChanged?.Invoke(this, c);
            e.Handled = true;
        };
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

        _textBackgroundChip.Background = TextBackgroundEnabled
            ? new SolidColorBrush(Color.FromArgb(200, 30, 30, 34))
            : Brushes.Transparent;
        _textBackgroundChip.BorderBrush = new SolidColorBrush(TextBackgroundEnabled
            ? Color.FromArgb(200, 72, 210, 110)
            : Color.FromArgb(48, 255, 255, 255));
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
            var chip = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Background = Brushes.Transparent,
                BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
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
            chip.MouseEnter += (sender, e) =>
            {
                if ((double)chip.Tag != CurrentStrokeWidth)
                {
                    chip.Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
                }
            };
            chip.MouseLeave += (sender, e) => UpdateWidthChip(chip, w);
            chip.MouseLeftButtonDown += (sender, e) =>
            {
                CurrentStrokeWidth = w;
                UpdateWidthChips();
                StrokeWidthChanged?.Invoke(this, w);
                e.Handled = true;
            };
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
            _customColorChip.BorderBrush = new SolidColorBrush(customActive
                ? Accent
                : Color.FromArgb(80, 255, 255, 255));
            _customColorChip.BorderThickness = new Thickness(customActive ? 2.5 : 1.5);
        }
    }

    private void UpdateColorChipBorder(Border chip, Color c)
    {
        var active = c == CurrentStroke;
        chip.BorderBrush = new SolidColorBrush(active ? Accent : Color.FromArgb(80, 255, 255, 255));
        chip.BorderThickness = new Thickness(active ? 2.5 : 1.5);
    }

    private void UpdateWidthChips()
    {
        foreach (var (w, chip) in _widthChips)
        {
            UpdateWidthChip(chip, w);
        }
    }

    private void UpdateWidthChip(Border chip, double w)
    {
        var active = Math.Abs(w - CurrentStrokeWidth) < 0.01;
        chip.Background = active
            ? new SolidColorBrush(Color.FromArgb(52, 72, 210, 110))
            : Brushes.Transparent;
        chip.BorderBrush = new SolidColorBrush(active
            ? Color.FromArgb(160, 72, 210, 110)
            : Color.FromArgb(48, 255, 255, 255));
    }
}
