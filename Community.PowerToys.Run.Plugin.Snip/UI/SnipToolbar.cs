// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Compact Fluent 2 floating annotation toolbar (Option 2): 6 primary
/// annotation slots with grouped popovers, compact smart/capture controls
/// with an overflow menu, right-anchored Confirm action, and a contextual
/// secondary attribute bar that collapses when the Select tool is active.
/// </summary>
public sealed class SnipToolbar : Border
{
    private static readonly Color Accent = Color.FromRgb(76, 194, 255);
    private static readonly Color BarBackground = Color.FromArgb(242, 30, 30, 34);
    private static readonly Color BarBorder = Color.FromArgb(38, 255, 255, 255);
    private static readonly Color SeparatorColor = Color.FromArgb(36, 255, 255, 255);
    private static readonly Color TextPrimary = Color.FromRgb(230, 230, 235);
    private static readonly Color TextMuted = Color.FromRgb(185, 185, 192);
    private static readonly Color ActiveFill = Color.FromArgb(52, 76, 194, 255);
    private static readonly Color ActiveBorder = Color.FromArgb(175, 76, 194, 255);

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

    private readonly ToolbarButton _selectButton;
    private readonly ToolbarButton _shapeSlot;
    private readonly ToolbarButton _arrowButton;
    private readonly ToolbarButton _penSlot;
    private readonly ToolbarButton _textButton;
    private readonly ToolbarButton _markSlot;
    private readonly ToolbarButton _moreCaptureButton;
    private readonly ToolbarButton _undoButton;
    private readonly ToolbarButton _redoButton;
    private readonly ToolbarButton? _scrollButton;
    private readonly ToolbarButton? _scrollUpButton;
    private readonly ToolbarButton? _recordButton;
    private readonly ToolbarButton _cancelButton;
    private readonly ToolbarButton _confirmButton;
    private readonly ToolbarButton? _saveButton;
    private readonly TextBlock _fontSizeText;
    private readonly ToolbarChip _aspectChip;
    private readonly TextBlock _aspectChipText;
    private readonly WrapPanel _root;
    private readonly Border _primaryBar;
    private readonly Border _secondaryBar;
    private readonly StackPanel _colorPanel;
    private readonly StackPanel _mosaicModePanel;
    private readonly StackPanel _widthPanel;
    private readonly StackPanel _fontPanel;
    private readonly Border _secondarySep;
    private readonly Dictionary<Color, ToolbarChip> _colorChips = new();
    private readonly Dictionary<double, ToolbarChip> _widthChips = new();
    private readonly Dictionary<MosaicEffectKind, ToolbarChip> _mosaicChips = new();
    private readonly List<double> _widthPresets = [2, 3, 5, 8];
    private readonly List<UIElement> _hiddenDuringScroll = new();
    private readonly List<Popup> _popovers = new();
    private readonly Popup _shapePopup;
    private readonly Popup _penPopup;
    private readonly Popup _markPopup;
    private readonly Popup _moreCapturePopup;
    private readonly List<UIElement> _liveCaptureMenuItems = new();
    private readonly Dictionary<string, Border> _popupItemBorders = new();

    private ToolbarChip _customColorChip = null!;
    private Brush _customColorChipBackground = null!;
    private ToolbarChip _textBackgroundChip = null!;
    private TextBlock _textBackgroundChipText = null!;
    private List<Color> _recentColors = new();
    private AnnotationKind? _selectedAnnotationKind;
    private string _lastShapeTool = ToolIds.Rect;
    private string _lastPenTool = ToolIds.Pen;
    private string _lastMarkTool = ToolIds.Step;
    private string _tipCancelDefault = string.Empty;
    private string _tipDoneDefault = string.Empty;
    private string _tipSaveDefault = string.Empty;
    private bool _scrollActive;
    private bool _scrollTilesPending;
    private bool _gifRecording;
    private bool _gifSaving;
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

        SyncLastGroupTool(ActiveTool);

        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);

        var layoutRoot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Child = layoutRoot;

        // Primary bar (~620px): 3 flat groups separated by subtle vertical hairlines.
        _root = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _primaryBar = new Border
        {
            Background = new SolidColorBrush(BarBackground),
            BorderBrush = new SolidColorBrush(BarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(7, 5, 7, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _root,
        };
        layoutRoot.Children.Add(_primaryBar);

        // --- Group 1: 6 primary annotation slots (covers all 10 tools) ---
        var toolRow = CreateInlineRow();
        _selectButton = AddToolIcon(toolRow, ToolIcons.Select, Properties.Resources.tip_select, true);
        _selectButton.Click += (sender, e) => SetActiveTool(ToolIds.Select);

        _shapeSlot = AddToolIcon(toolRow, ToolIconFor(_lastShapeTool), ToolTipFor(_lastShapeTool), true);
        _shapeSlot.HasDropdown = true;
        _shapePopup = BuildToolPopup(
            _shapeSlot,
            [
                (ToolIds.Rect, ToolIcons.Rect, Properties.Resources.tip_rect),
                (ToolIds.Ellipse, ToolIcons.Ellipse, Properties.Resources.tip_ellipse),
                (ToolIds.Line, ToolIcons.Line, Properties.Resources.tip_line),
            ]);
        _shapeSlot.Click += (sender, e) => HandleGroupSlotClick(_shapePopup, IsShapeTool(ActiveTool), _lastShapeTool);

        _arrowButton = AddToolIcon(toolRow, ToolIcons.Arrow, Properties.Resources.tip_arrow, true);
        _arrowButton.Click += (sender, e) => SetActiveTool(ToolIds.Arrow);

        _penSlot = AddToolIcon(toolRow, ToolIconFor(_lastPenTool), ToolTipFor(_lastPenTool), true);
        _penSlot.HasDropdown = true;
        _penPopup = BuildToolPopup(
            _penSlot,
            [
                (ToolIds.Pen, ToolIcons.Pen, Properties.Resources.tip_pen),
                (ToolIds.Highlight, ToolIcons.Highlight, Properties.Resources.tip_highlight),
            ]);
        _penSlot.Click += (sender, e) => HandleGroupSlotClick(_penPopup, IsPenTool(ActiveTool), _lastPenTool);

        _textButton = AddToolIcon(toolRow, ToolIcons.Text, Properties.Resources.tip_text, true);
        _textButton.Click += (sender, e) => SetActiveTool(ToolIds.Text);

        _markSlot = AddToolIcon(toolRow, ToolIconFor(_lastMarkTool), ToolTipFor(_lastMarkTool), true);
        _markSlot.HasDropdown = true;
        _markPopup = BuildToolPopup(
            _markSlot,
            [
                (ToolIds.Step, ToolIcons.Step, Properties.Resources.tip_step),
                (ToolIds.Mosaic, ToolIcons.Mosaic, ToolTipFor(ToolIds.Mosaic)),
            ]);
        _markSlot.Click += (sender, e) => HandleGroupSlotClick(_markPopup, IsMarkTool(ActiveTool), _lastMarkTool);

        _root.Children.Add(toolRow);
        _hiddenDuringScroll.Add(toolRow);

        var sepTools = Separator();
        _root.Children.Add(sepTools);
        _hiddenDuringScroll.Add(sepTools);

        // --- Group 2: Smart & Capture ---
        var smartRow = CreateInlineRow();

        _aspectChipText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(TextPrimary),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _aspectChip = new ToolbarChip
        {
            MinWidth = 40,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(1, 0, 2, 0),
            Padding = new Thickness(6, 0, 6, 0),
            Child = _aspectChipText,
            IsToggle = false,
        };
        _aspectChip.Click += (sender, e) =>
            SetAspectRatio(SelectionGeometry.Next(AspectRatio));
        _aspectChip.SecondaryClick += (sender, e) => PromptCustomAspectRatio();
        _aspectChip.MouseRightButtonDown += (sender, e) =>
        {
            PromptCustomAspectRatio();
            e.Handled = true;
        };
        smartRow.Children.Add(_aspectChip);
        _hiddenDuringScroll.Add(_aspectChip);

        var ocrBtn = AddToolIcon(smartRow, ToolIcons.Ocr, Properties.Resources.tip_ocr, false);
        ocrBtn.Click += (sender, e) => ExtractTextClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(ocrBtn);

        var trBtn = AddToolIcon(smartRow, ToolIcons.Translate, Properties.Resources.tip_translate, false);
        trBtn.Click += (sender, e) => TranslateImageClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(trBtn);

        var pinBtn = AddToolIcon(smartRow, ToolIcons.Pin, Properties.Resources.tip_pin, false);
        pinBtn.Click += (sender, e) => PinClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(pinBtn);

        _moreCaptureButton = AddToolIcon(smartRow, ToolIcons.MoreHorizontal, Properties.Resources.tip_more_capture, false);
        _moreCaptureButton.HasDropdown = true;
        _moreCapturePopup = BuildMoreCapturePopup(_moreCaptureButton);
        _moreCaptureButton.Click += (sender, e) => TogglePopup(_moreCapturePopup);
        smartRow.Children.Remove(_moreCaptureButton);
        smartRow.Children.Add(_moreCaptureButton);
        _hiddenDuringScroll.Add(_moreCaptureButton);

        // Active-session stop buttons surface inline only while scrolling/recording.
        if (EnableScrollCapture)
        {
            _scrollButton = AddToolIcon(smartRow, ToolIcons.ScrollCapture, Properties.Resources.tip_scroll, true);
            _scrollButton.Visibility = Visibility.Collapsed;
            _scrollButton.Click += (sender, e) => ScrollCaptureClicked?.Invoke(this, EventArgs.Empty);

            _scrollUpButton = AddToolIcon(smartRow, ToolIcons.ScrollCaptureUp, Properties.Resources.tip_scroll_up, true);
            _scrollUpButton.Visibility = Visibility.Collapsed;
            _scrollUpButton.Click += (sender, e) => ScrollUpCaptureClicked?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _scrollButton = null;
            _scrollUpButton = null;
        }

        if (request.EnableGifRecording)
        {
            _recordButton = AddToolIcon(smartRow, ToolIcons.Record, Properties.Resources.tip_record_gif, true);
            _recordButton.Visibility = Visibility.Collapsed;
            _recordButton.Click += (sender, e) => RecordGifClicked?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _recordButton = null;
        }

        _root.Children.Add(smartRow);

        var sepActions = Separator();
        _root.Children.Add(sepActions);

        // --- Group 3: History & Terminal Actions (Confirm always far right) ---
        var actionRow = CreateInlineRow();

        _undoButton = AddToolIcon(actionRow, ToolIcons.Undo, Properties.Resources.tip_undo, false);
        _undoButton.IsEnabled = false;
        _undoButton.Opacity = 0.38;
        _undoButton.Click += (sender, e) => UndoClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(_undoButton);

        _redoButton = AddToolIcon(actionRow, ToolIcons.Redo, Properties.Resources.tip_redo, false);
        _redoButton.IsEnabled = false;
        _redoButton.Opacity = 0.38;
        _redoButton.Click += (sender, e) => RedoClicked?.Invoke(this, EventArgs.Empty);
        _hiddenDuringScroll.Add(_redoButton);

        _tipSaveDefault = Properties.Resources.tip_save;
        if (ShowSaveButton)
        {
            _saveButton = AddToolIcon(actionRow, ToolIcons.Save, _tipSaveDefault, false);
            _saveButton.Click += (sender, e) => SaveClicked?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _saveButton = null;
        }

        _tipCancelDefault = Properties.Resources.tip_cancel;
        _cancelButton = AddToolIcon(actionRow, ToolIcons.Cancel, _tipCancelDefault, false);
        _cancelButton.Click += (sender, e) => CancelClicked?.Invoke(this, EventArgs.Empty);

        _tipDoneDefault = Properties.Resources.tip_done;
        _confirmButton = AddToolIcon(actionRow, ToolIcons.Done, _tipDoneDefault, false);
        _confirmButton.IsAccent = true;
        _confirmButton.Margin = new Thickness(3, 0, 0, 0);
        _confirmButton.Click += (sender, e) => ConfirmClicked?.Invoke(this, EventArgs.Empty);

        _root.Children.Add(actionRow);

        // --- Row 2: Contextual secondary attribute bar ---
        var secondaryRow = CreateInlineRow();

        _colorPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        RebuildColorChips();
        secondaryRow.Children.Add(_colorPanel);

        _mosaicModePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        BuildMosaicModeChips(_mosaicModePanel);
        secondaryRow.Children.Add(_mosaicModePanel);

        _secondarySep = Separator();
        _secondarySep.Margin = new Thickness(6, 0, 6, 0);
        secondaryRow.Children.Add(_secondarySep);

        _widthPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        AddWidthChips(_widthPanel);
        secondaryRow.Children.Add(_widthPanel);

        _fontPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var fontSmaller = AddToolIcon(_fontPanel, ToolIcons.Minus, Properties.Resources.tip_font_smaller, false);
        fontSmaller.Click += (sender, e) => FontSizeStepClicked?.Invoke(this, -1);
        _fontSizeText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(TextPrimary),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            MinWidth = 34,
            TextAlignment = TextAlignment.Center,
        };
        _fontPanel.Children.Add(_fontSizeText);
        var fontLarger = AddToolIcon(_fontPanel, ToolIcons.Plus, Properties.Resources.tip_font_larger, false);
        fontLarger.Click += (sender, e) => FontSizeStepClicked?.Invoke(this, 1);
        secondaryRow.Children.Add(_fontPanel);

        _secondaryBar = new Border
        {
            Background = new SolidColorBrush(BarBackground),
            BorderBrush = new SolidColorBrush(BarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = secondaryRow,
        };
        layoutRoot.Children.Add(_secondaryBar);

        UpdateActiveTool();
        UpdateMosaicToolTip();
        UpdateMosaicChips();
        UpdateColorChips();
        UpdateWidthChips();
        UpdateAspectChip();
        UpdateSecondaryBarVisibility();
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

    /// <summary>Raised when the user requests a rotation or mirror flip from the overflow menu.</summary>
    public event EventHandler<ImageTransformKind>? ImageTransformRequested;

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

    public string ActiveTool { get; private set; }

    public bool ShowSaveButton { get; }

    public bool EnableScrollCapture { get; private set; }

    /// <summary>Whether GIF recording is offered (overflow menu + Shift+R).</summary>
    public bool EnableGifRecording { get; private set; }

    public Color CurrentStroke { get; private set; }

    /// <summary>Whether new text annotations get a rounded background (toolbar chip).</summary>
    public bool TextBackgroundEnabled { get; private set; }

    public double CurrentStrokeWidth { get; private set; }

    /// <summary>Font size shown between the A- / A+ buttons (display only; the canvas owns the value).</summary>
    public double CurrentFontSize { get; private set; } = TextFontSizes.Default;

    public MosaicEffectKind CurrentMosaicEffect { get; private set; } = MosaicEffectKind.Pixelate;

    internal Visibility SecondaryBarVisibility => _secondaryBar.Visibility;

    internal Visibility ColorPanelVisibility => _colorPanel.Visibility;

    internal Visibility WidthPanelVisibility => _widthPanel.Visibility;

    internal Visibility FontPanelVisibility => _fontPanel.Visibility;

    internal Visibility MosaicPanelVisibility => _mosaicModePanel.Visibility;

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

    /// <summary>Refreshes the recent-color chips (most recent first).</summary>
    public void SetRecentColors(IReadOnlyList<Color> colors)
    {
        _recentColors = new List<Color>(colors);
        RebuildColorChips();
        UpdateColorChips();
        UpdateSecondaryBarVisibility();
    }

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

    /// <summary>Sets the mosaic effect mode and notifies listeners.</summary>
    public void SetMosaicEffect(MosaicEffectKind effect)
    {
        if (CurrentMosaicEffect == effect)
        {
            return;
        }

        CurrentMosaicEffect = effect;
        UpdateMosaicToolTip();
        UpdateMosaicChips();
        UpdateSecondaryBarVisibility();
        MosaicEffectChanged?.Invoke(this, effect);
    }

    /// <summary>
    /// Synchronizes the secondary attribute bar with the currently selected
    /// annotation (in Select mode) without firing restyle events back into
    /// the canvas. Passing <c>null</c> collapses the secondary bar when Select
    /// mode is active.
    /// </summary>
    public void SyncSelectedAnnotation(Annotation? selected)
    {
        _selectedAnnotationKind = selected?.Kind;
        if (selected != null)
        {
            if (selected is MosaicAnnotation mosaic)
            {
                CurrentMosaicEffect = mosaic.Effect;
                UpdateMosaicToolTip();
                UpdateMosaicChips();
                if (mosaic.Effect == MosaicEffectKind.SolidRedact)
                {
                    CurrentStroke = mosaic.Stroke;
                    UpdateColorChips();
                }

                CurrentStrokeWidth = mosaic.StrokeWidth;
                UpdateWidthChips();
            }
            else if (selected is TextAnnotation text)
            {
                CurrentStroke = text.Stroke;
                UpdateColorChips();
                TextBackgroundEnabled = text.BackgroundColor.HasValue;
                UpdateTextBackgroundChip();
                SetFontSize(text.FontSize);
            }
            else
            {
                CurrentStroke = selected.Stroke;
                UpdateColorChips();
                CurrentStrokeWidth = selected.StrokeWidth;
                UpdateWidthChips();
            }
        }

        UpdateSecondaryBarVisibility();
        InvalidateLayoutCache();
    }

    /// <summary>
    /// Hides live-desktop-only scroll/GIF capture items after a live capture
    /// is promoted to centered image-edit mode (e.g. via rotate/flip).
    /// </summary>
    internal void DisableLiveDesktopCaptureTools()
    {
        EnableScrollCapture = false;
        EnableGifRecording = false;
        foreach (var item in _liveCaptureMenuItems)
        {
            item.Visibility = Visibility.Collapsed;
        }

        if (_scrollButton != null)
        {
            _scrollButton.Visibility = Visibility.Collapsed;
        }

        if (_scrollUpButton != null)
        {
            _scrollUpButton.Visibility = Visibility.Collapsed;
        }

        if (_recordButton != null)
        {
            _recordButton.Visibility = Visibility.Collapsed;
        }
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

    /// <summary>
    /// Fits the toolbar into <paramref name="viewport"/> (the monitor area
    /// in DIP): groups wrap to additional rows at the viewport width, and
    /// if even the wrapped toolbar is taller than the viewport (or a
    /// single group is wider than it), the whole toolbar scales down.
    /// </summary>
    internal void ConstrainToViewport(Size viewport)
    {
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

        // Minus _primaryBar horizontal padding/border, so the wrapped bar stays inside.
        _root.MaxWidth = Math.Max(144, availableWidth - 16);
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
    /// <paramref name="available"/>, never above 1 and never below 0.35.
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
        _gifRecording = recording;
        _gifSaving = saving;

        // The secondary bar collapses while recording/saving; without
        // this it stayed expanded through the encode phase and only
        // caught up on the next tool switch.
        UpdateSecondaryBarVisibility();
        if (_recordButton == null)
        {
            return;
        }

        bool showInline = recording || saving;
        _recordButton.Visibility = showInline ? Visibility.Visible : Visibility.Collapsed;
        _recordButton.IsEnabled = !saving;
        _recordButton.IsAccent = recording;
        _recordButton.IsChecked = recording;
        _recordButton.ToolTip = saving
            ? Properties.Resources.gif_encoding
            : recording ? Properties.Resources.gif_recording_stop : Properties.Resources.tip_record_gif;
        InvalidateLayoutCache();
    }

    public void SetActiveTool(string id)
    {
        CloseAllPopovers();
        if (ActiveTool == id)
        {
            if (id == ToolIds.Mosaic)
            {
                var next = CurrentMosaicEffect switch
                {
                    MosaicEffectKind.Pixelate => MosaicEffectKind.GaussianBlur,
                    MosaicEffectKind.GaussianBlur => MosaicEffectKind.SolidRedact,
                    _ => MosaicEffectKind.Pixelate,
                };
                SetMosaicEffect(next);
            }

            return;
        }

        ActiveTool = id;
        if (id != ToolIds.Select)
        {
            _selectedAnnotationKind = null;
        }

        SyncLastGroupTool(id);
        UpdateActiveTool();
        UpdateMosaicToolTip();
        UpdateSecondaryBarVisibility();
        InvalidateLayoutCache();
        ToolChanged?.Invoke(this, id);
    }

    /// <summary>Hide annotation tools while scroll capture is running; toggle scroll stop controls.</summary>
    public void SetScrollCaptureActive(bool active, bool scrollUp = false)
    {
        CloseAllPopovers();
        _scrollActive = active;

        bool focusWillHide = active
            && Keyboard.FocusedElement is DependencyObject focused
            && _hiddenDuringScroll.Any(hidden => IsWithin(focused, hidden));

        foreach (var c in _hiddenDuringScroll)
        {
            c.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        }

        if (_scrollButton != null)
        {
            _scrollButton.Visibility = active && !scrollUp ? Visibility.Visible : Visibility.Collapsed;
            _scrollButton.IsActive = active && !scrollUp;
            _scrollButton.ToolTip = active
                ? Properties.Resources.tip_scroll_stop
                : Properties.Resources.tip_scroll;
        }

        if (_scrollUpButton != null)
        {
            _scrollUpButton.Visibility = active && scrollUp ? Visibility.Visible : Visibility.Collapsed;
            _scrollUpButton.IsActive = active && scrollUp;
            _scrollUpButton.ToolTip = active
                ? Properties.Resources.tip_scroll_stop
                : Properties.Resources.tip_scroll_up;
        }

        if (focusWillHide)
        {
            var target = scrollUp ? _scrollUpButton : _scrollButton;
            if (target == null || !target.Focus())
            {
                _confirmButton.Focus();
            }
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

        UpdateSecondaryBarVisibility();
        InvalidateLayoutCache();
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

    private static bool IsShapeTool(string id)
        => id is ToolIds.Rect or ToolIds.Ellipse or ToolIds.Line;

    private static bool IsPenTool(string id)
        => id is ToolIds.Pen or ToolIds.Highlight;

    private static bool IsMarkTool(string id)
        => id is ToolIds.Step or ToolIds.Mosaic;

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

    private static StackPanel CreateInlineRow() => new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border Separator() => new()
    {
        Width = 1,
        Height = 18,
        Margin = new Thickness(6, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(SeparatorColor),
    };

    private static ToolbarButton AddToolIcon(Panel panel, string geom, string tip, bool isToggle)
    {
        var b = new ToolbarButton
        {
            IsToggle = isToggle,
            Geometry = geom,
            ToolTip = tip,
            Margin = new Thickness(1, 0, 1, 0),
        };
        panel.Children.Add(b);
        return b;
    }

    private static string ToolIconFor(string id) => id switch
    {
        ToolIds.Ellipse => ToolIcons.Ellipse,
        ToolIds.Line => ToolIcons.Line,
        ToolIds.Highlight => ToolIcons.Highlight,
        ToolIds.Mosaic => ToolIcons.Mosaic,
        ToolIds.Step => ToolIcons.Step,
        ToolIds.Pen => ToolIcons.Pen,
        _ => ToolIcons.Rect,
    };

    private string ToolTipFor(string id) => id switch
    {
        ToolIds.Ellipse => Properties.Resources.tip_ellipse,
        ToolIds.Line => Properties.Resources.tip_line,
        ToolIds.Highlight => Properties.Resources.tip_highlight,
        ToolIds.Step => Properties.Resources.tip_step,
        ToolIds.Pen => Properties.Resources.tip_pen,
        ToolIds.Mosaic => MosaicEffectTip(CurrentMosaicEffect),
        _ => Properties.Resources.tip_rect,
    };

    private static string MosaicEffectTip(MosaicEffectKind effect) => effect switch
    {
        MosaicEffectKind.GaussianBlur => Properties.Resources.mosaic_effect_blur,
        MosaicEffectKind.SolidRedact => Properties.Resources.mosaic_effect_redact,
        _ => Properties.Resources.mosaic_effect_pixelate,
    };

    private static string MosaicEffectShortLabel(MosaicEffectKind effect) => effect switch
    {
        MosaicEffectKind.GaussianBlur => Properties.Resources.mosaic_short_blur,
        MosaicEffectKind.SolidRedact => Properties.Resources.mosaic_short_redact,
        _ => Properties.Resources.mosaic_short_pixelate,
    };

    private void SyncLastGroupTool(string id)
    {
        if (IsShapeTool(id))
        {
            _lastShapeTool = id;
        }
        else if (IsPenTool(id))
        {
            _lastPenTool = id;
        }
        else if (IsMarkTool(id))
        {
            _lastMarkTool = id;
        }
    }

    private void InvalidateLayoutCache()
    {
        _lastConstrainedViewport = default;
        InvalidateMeasure();
    }

    private void HandleGroupSlotClick(Popup popup, bool isGroupActive, string lastToolId)
    {
        if (!isGroupActive)
        {
            SetActiveTool(lastToolId);
            TogglePopup(popup);
        }
        else
        {
            TogglePopup(popup);
        }
    }

    internal bool HasOpenPopover => _popovers.Any(popup => popup.IsOpen);

    /// <summary>Close any open popover; true when one was open (Esc layer).</summary>
    internal bool CloseOpenPopover()
    {
        if (!HasOpenPopover)
        {
            return false;
        }

        CloseAllPopovers();
        return true;
    }

    private void TogglePopup(Popup target)
    {
        bool willOpen = !target.IsOpen;
        CloseAllPopovers();
        if (willOpen)
        {
            UpdatePopupHighlights();
            target.IsOpen = true;

            // Keyboard users land on the active item (or the first) so
            // Up/Down + Enter work without the mouse; Esc is layered in
            // SnipWindow and closes only the popover.
            if (target.Child is Border border && border.Child is StackPanel panel)
            {
                var items = panel.Children.OfType<Border>().ToList();
                var focusTarget = items.FirstOrDefault(item => item.Tag as string == "active")
                    ?? items.FirstOrDefault();
                focusTarget?.Focus();
            }
        }
    }

    private void CloseAllPopovers()
    {
        foreach (var popup in _popovers)
        {
            popup.IsOpen = false;
        }
    }

    private Popup CreateDarkPopup(UIElement target, StackPanel itemsPanel)
    {
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(248, 30, 30, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
            Child = itemsPanel,
        };
        var popup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = border,
        };
        _popovers.Add(popup);
        return popup;
    }

    private Popup BuildToolPopup(UIElement target, (string Id, string Icon, string Label)[] items)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical, MinWidth = 148 };
        foreach (var item in items)
        {
            var row = CreatePopupMenuItem(item.Icon, item.Label, () => SetActiveTool(item.Id));
            _popupItemBorders[item.Id] = row;
            panel.Children.Add(row);
        }

        return CreateDarkPopup(target, panel);
    }

    private Popup BuildMoreCapturePopup(UIElement target)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical, MinWidth = 180 };
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.QrCode,
            Properties.Resources.toolbar_scan_qr,
            () =>
            {
                CloseAllPopovers();
                ScanQrClicked?.Invoke(this, EventArgs.Empty);
            }));

        if (EnableScrollCapture)
        {
            var scrollDownItem = CreatePopupMenuItem(
                ToolIcons.ScrollCapture,
                Properties.Resources.tip_scroll,
                () =>
                {
                    CloseAllPopovers();
                    ScrollCaptureClicked?.Invoke(this, EventArgs.Empty);
                });
            _liveCaptureMenuItems.Add(scrollDownItem);
            panel.Children.Add(scrollDownItem);

            var scrollUpItem = CreatePopupMenuItem(
                ToolIcons.ScrollCaptureUp,
                Properties.Resources.tip_scroll_up,
                () =>
                {
                    CloseAllPopovers();
                    ScrollUpCaptureClicked?.Invoke(this, EventArgs.Empty);
                });
            _liveCaptureMenuItems.Add(scrollUpItem);
            panel.Children.Add(scrollUpItem);
        }

        if (EnableGifRecording)
        {
            var gifItem = CreatePopupMenuItem(
                ToolIcons.Record,
                Properties.Resources.tip_record_gif,
                () =>
                {
                    CloseAllPopovers();
                    RecordGifClicked?.Invoke(this, EventArgs.Empty);
                });
            _liveCaptureMenuItems.Add(gifItem);
            panel.Children.Add(gifItem);
        }

        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(6, 4, 6, 4),
            Background = new SolidColorBrush(SeparatorColor),
        });
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.RotateRight,
            Properties.Resources.toolbar_rotate_cw,
            () =>
            {
                CloseAllPopovers();
                ImageTransformRequested?.Invoke(this, ImageTransformKind.RotateClockwise);
            }));
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.RotateLeft,
            Properties.Resources.toolbar_rotate_ccw,
            () =>
            {
                CloseAllPopovers();
                ImageTransformRequested?.Invoke(this, ImageTransformKind.RotateCounterClockwise);
            }));
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.FlipHorizontal,
            Properties.Resources.toolbar_flip_h,
            () =>
            {
                CloseAllPopovers();
                ImageTransformRequested?.Invoke(this, ImageTransformKind.FlipHorizontal);
            }));
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.FlipVertical,
            Properties.Resources.toolbar_flip_v,
            () =>
            {
                CloseAllPopovers();
                ImageTransformRequested?.Invoke(this, ImageTransformKind.FlipVertical);
            }));

        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(6, 4, 6, 4),
            Background = new SolidColorBrush(SeparatorColor),
        });
        panel.Children.Add(CreatePopupMenuItem(
            ToolIcons.Help,
            Properties.Resources.tip_help,
            () =>
            {
                CloseAllPopovers();
                HelpClicked?.Invoke(this, EventArgs.Empty);
            }));

        return CreateDarkPopup(target, panel);
    }

    private static Border CreatePopupMenuItem(string iconGeom, string label, Action onClick)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = System.Windows.Media.Geometry.Parse(iconGeom),
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush(TextPrimary),
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            IsHitTestVisible = false,
        };
        var text = new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(TextPrimary),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(icon);
        content.Children.Add(text);

        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 10, 6),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = content,

            // Grouped tools were mouse-only after the Fluent 2 regroup:
            // make each item focusable, named for screen readers, and
            // activatable with Enter/Space + Up/Down navigation.
            Focusable = true,
        };
        AutomationProperties.SetName(row, label);
        row.GotKeyboardFocus += (sender, e) =>
        {
            if (row.Tag as string != "active")
            {
                row.Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
            }

            row.BorderBrush = new SolidColorBrush(ActiveBorder);
        };
        row.LostKeyboardFocus += (sender, e) =>
        {
            if (row.Tag as string != "active")
            {
                row.Background = Brushes.Transparent;
                row.BorderBrush = Brushes.Transparent;
            }
        };
        row.KeyDown += (sender, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                onClick();
                e.Handled = true;
            }
            else if (e.Key is Key.Up or Key.Down)
            {
                if (row.Parent is StackPanel panel)
                {
                    var items = panel.Children.OfType<Border>().ToList();
                    int index = items.IndexOf(row);
                    int next = e.Key == Key.Down
                        ? Math.Min(index + 1, items.Count - 1)
                        : Math.Max(index - 1, 0);
                    items[next].Focus();
                }

                e.Handled = true;
            }
        };
        row.MouseEnter += (sender, e) =>
        {
            if (row.Tag as string != "active")
            {
                row.Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
            }
        };
        row.MouseLeave += (sender, e) =>
        {
            if (row.Tag as string != "active")
            {
                row.Background = Brushes.Transparent;
            }
        };
        row.MouseLeftButtonUp += (sender, e) =>
        {
            onClick();
            e.Handled = true;
        };
        return row;
    }

    private void UpdatePopupHighlights()
    {
        foreach (var (id, border) in _popupItemBorders)
        {
            bool active = id == ActiveTool;
            border.Tag = active ? "active" : null;
            border.Background = active ? new SolidColorBrush(ActiveFill) : Brushes.Transparent;
            border.BorderBrush = active ? new SolidColorBrush(ActiveBorder) : Brushes.Transparent;
        }
    }

    private void PromptCustomAspectRatio()
    {
        CloseAllPopovers();
        var owner = Window.GetWindow(this);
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
            locked ? new SolidColorBrush(ActiveFill) : Brushes.Transparent,
            new SolidColorBrush(locked ? ActiveBorder : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
        _aspectChipText.Foreground = new SolidColorBrush(locked
            ? Color.FromRgb(230, 247, 255)
            : TextPrimary);
    }

    private void UpdateMosaicToolTip()
    {
        string mosaicTip = MosaicEffectTip(CurrentMosaicEffect);
        if (_lastMarkTool == ToolIds.Mosaic)
        {
            _markSlot.ToolTip = mosaicTip;
        }

        if (_popupItemBorders.TryGetValue(ToolIds.Mosaic, out var row)
            && row.Child is StackPanel panel
            && panel.Children.Count > 1
            && panel.Children[1] is TextBlock label)
        {
            label.Text = mosaicTip;
        }
    }

    private void BuildMosaicModeChips(StackPanel panel)
    {
        MosaicEffectKind[] kinds =
        [
            MosaicEffectKind.Pixelate,
            MosaicEffectKind.GaussianBlur,
            MosaicEffectKind.SolidRedact,
        ];
        foreach (var kind in kinds)
        {
            var text = new TextBlock
            {
                Text = MosaicEffectShortLabel(kind),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            var chip = new ToolbarChip
            {
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(1, 0, 1, 0),
                Padding = new Thickness(8, 0, 8, 0),
                Child = text,
                Tag = kind,
                ToolTip = MosaicEffectTip(kind),
            };
            AutomationProperties.SetName(chip, MosaicEffectTip(kind));
            chip.Click += (sender, e) => SetMosaicEffect(kind);
            _mosaicChips[kind] = chip;
            panel.Children.Add(chip);
        }
    }

    private void UpdateMosaicChips()
    {
        foreach (var (kind, chip) in _mosaicChips)
        {
            bool active = kind == CurrentMosaicEffect;
            chip.IsChecked = active;
            chip.SetChrome(
                active ? new SolidColorBrush(ActiveFill) : Brushes.Transparent,
                new SolidColorBrush(active ? ActiveBorder : Color.FromArgb(40, 255, 255, 255)),
                new Thickness(1));
            if (chip.Child is TextBlock text)
            {
                text.Foreground = new SolidColorBrush(active
                    ? Color.FromRgb(230, 247, 255)
                    : TextMuted);
            }
        }
    }

    private void UpdateSecondaryBarVisibility()
    {
        // Park keyboard focus before collapsing the panel that holds it:
        // a collapsed focused chip drops focus to nothing and the next
        // Enter confirms the whole image instead of activating a control.
        bool focusInSecondary = Keyboard.FocusedElement is DependencyObject focused
            && IsWithin(focused, _secondaryBar);

        if (_scrollActive || _gifRecording || _gifSaving)
        {
            _secondaryBar.Visibility = Visibility.Collapsed;
            if (focusInSecondary)
            {
                ActiveToolButton().Focus();
            }

            return;
        }

        if (ActiveTool == ToolIds.Select)
        {
            if (_selectedAnnotationKind == null)
            {
                _secondaryBar.Visibility = Visibility.Collapsed;
                if (focusInSecondary)
                {
                    ActiveToolButton().Focus();
                }

                return;
            }

            _secondaryBar.Visibility = Visibility.Visible;
            if (_selectedAnnotationKind == AnnotationKind.Text)
            {
                _colorPanel.Visibility = Visibility.Visible;
                _textBackgroundChip.Visibility = Visibility.Visible;
                _mosaicModePanel.Visibility = Visibility.Collapsed;
                _secondarySep.Visibility = Visibility.Visible;
                _widthPanel.Visibility = Visibility.Collapsed;
                _fontPanel.Visibility = Visibility.Visible;
            }
            else if (_selectedAnnotationKind == AnnotationKind.Mosaic)
            {
                _colorPanel.Visibility = CurrentMosaicEffect == MosaicEffectKind.SolidRedact
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                _textBackgroundChip.Visibility = Visibility.Collapsed;
                _mosaicModePanel.Visibility = Visibility.Visible;
                _secondarySep.Visibility = Visibility.Visible;
                _widthPanel.Visibility = Visibility.Visible;
                _fontPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                _colorPanel.Visibility = Visibility.Visible;
                _textBackgroundChip.Visibility = Visibility.Collapsed;
                _mosaicModePanel.Visibility = Visibility.Collapsed;
                _secondarySep.Visibility = Visibility.Visible;
                _widthPanel.Visibility = Visibility.Visible;
                _fontPanel.Visibility = Visibility.Collapsed;
            }

            if (focusInSecondary
                && Keyboard.FocusedElement is DependencyObject stillSelFocused
                && IsWithin(stillSelFocused, _secondaryBar)
                && !IsEffectivelyVisible(stillSelFocused))
            {
                ActiveToolButton().Focus();
            }

            return;
        }

        _secondaryBar.Visibility = Visibility.Visible;
        if (ActiveTool == ToolIds.Text)
        {
            _colorPanel.Visibility = Visibility.Visible;
            _textBackgroundChip.Visibility = Visibility.Visible;
            _mosaicModePanel.Visibility = Visibility.Collapsed;
            _secondarySep.Visibility = Visibility.Visible;
            _widthPanel.Visibility = Visibility.Collapsed;
            _fontPanel.Visibility = Visibility.Visible;
        }
        else if (ActiveTool == ToolIds.Mosaic)
        {
            _colorPanel.Visibility = Visibility.Collapsed;
            _textBackgroundChip.Visibility = Visibility.Collapsed;
            _mosaicModePanel.Visibility = Visibility.Visible;
            _secondarySep.Visibility = Visibility.Visible;
            _widthPanel.Visibility = Visibility.Visible;
            _fontPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            _colorPanel.Visibility = Visibility.Visible;
            _textBackgroundChip.Visibility = Visibility.Collapsed;
            _mosaicModePanel.Visibility = Visibility.Collapsed;
            _secondarySep.Visibility = Visibility.Visible;
            _widthPanel.Visibility = Visibility.Visible;
            _fontPanel.Visibility = Visibility.Collapsed;
        }

        if (focusInSecondary
            && Keyboard.FocusedElement is DependencyObject stillFocused
            && IsWithin(stillFocused, _secondaryBar)
            && !IsEffectivelyVisible(stillFocused))
        {
            ActiveToolButton().Focus();
        }
    }

    private ToolbarButton ActiveToolButton() => ActiveTool switch
    {
        ToolIds.Select => _selectButton,
        ToolIds.Arrow => _arrowButton,
        ToolIds.Text => _textButton,
        _ when IsShapeTool(ActiveTool) => _shapeSlot,
        _ when IsPenTool(ActiveTool) => _penSlot,
        _ when IsMarkTool(ActiveTool) => _markSlot,
        _ => _selectButton,
    };

    private static bool IsEffectivelyVisible(DependencyObject element)
    {
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// (Re)builds the color row: preset palette, up to four recent custom
    /// colors, the custom-color picker chip, and the text-background toggle.
    /// </summary>
    private void RebuildColorChips()
    {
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
        CloseAllPopovers();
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
            TextBackgroundEnabled ? new SolidColorBrush(ActiveFill) : Brushes.Transparent,
            new SolidColorBrush(TextBackgroundEnabled ? ActiveBorder : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
        _textBackgroundChipText.Foreground = new SolidColorBrush(TextBackgroundEnabled
            ? Color.FromRgb(230, 247, 255)
            : TextMuted);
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
        _shapeSlot.Geometry = ToolIconFor(_lastShapeTool);
        _shapeSlot.ToolTip = ToolTipFor(_lastShapeTool);
        _penSlot.Geometry = ToolIconFor(_lastPenTool);
        _penSlot.ToolTip = ToolTipFor(_lastPenTool);
        _markSlot.Geometry = ToolIconFor(_lastMarkTool);
        _markSlot.ToolTip = ToolTipFor(_lastMarkTool);

        _selectButton.IsActive = ActiveTool == ToolIds.Select;
        _shapeSlot.IsActive = IsShapeTool(ActiveTool);
        _arrowButton.IsActive = ActiveTool == ToolIds.Arrow;
        _penSlot.IsActive = IsPenTool(ActiveTool);
        _textButton.IsActive = ActiveTool == ToolIds.Text;
        _markSlot.IsActive = IsMarkTool(ActiveTool);
        UpdatePopupHighlights();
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
            active ? new SolidColorBrush(ActiveFill) : Brushes.Transparent,
            new SolidColorBrush(active ? ActiveBorder : Color.FromArgb(48, 255, 255, 255)),
            new Thickness(1));
    }
}
