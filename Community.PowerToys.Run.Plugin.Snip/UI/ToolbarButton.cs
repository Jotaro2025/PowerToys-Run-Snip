// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Compact icon button with rounded chrome, hover/press/active feedback.
/// See <see cref="ToolbarControlBase"/> for the keyboard/mouse/automation
/// contract; the tooltip doubles as the screen-reader name.
/// </summary>
public sealed class ToolbarButton : ToolbarControlBase
{
    private static readonly Color Accent = Color.FromRgb(76, 194, 255);
    private static readonly Color AccentHover = Color.FromRgb(96, 205, 255);
    private static readonly Color AccentPressed = Color.FromRgb(59, 180, 242);
    private static readonly Color AccentIcon = Color.FromRgb(0, 27, 46);
    private static readonly Color IconDefault = Color.FromRgb(210, 210, 214);
    private static readonly Color IconActive = Color.FromRgb(230, 247, 255);

    private readonly Path _icon;
    private readonly Path _chevron;

    public ToolbarButton()
    {
        Width = 28;
        Height = 28;
        MinWidth = 28;
        MinHeight = 28;
        Padding = new Thickness(5);
        CornerRadius = new CornerRadius(6);
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);

        _icon = new Path
        {
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };

        _chevron = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M0,0 L2.5,2.5 L5,0"),
            Width = 5,
            Height = 3,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -2, -2),
            StrokeThickness = 1.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        var grid = new Grid();
        grid.Children.Add(_icon);
        grid.Children.Add(_chevron);
        Child = grid;
        UpdateChrome();
    }

    /// <summary>SVG-style path geometry data for the icon. Empty clears the icon.</summary>
    public string? Geometry
    {
        get => field;
        set
        {
            field = value;
            RebuildIcon();
        }
    }

    public bool IsActive
    {
        get => field;
        set
        {
            field = value;
            IsChecked = value;
            UpdateChrome();
        }
    }

    public bool IsAccent
    {
        get => field;
        set
        {
            field = value;
            UpdateChrome();
        }
    }

    /// <summary>Shows a subtle bottom-right chevron when the button opens a grouped menu.</summary>
    public bool HasDropdown
    {
        get => field;
        set
        {
            field = value;
            UpdateDropdownIndicator();
        }
    }

    private void RebuildIcon()
    {
        if (_icon == null)
        {
            return;
        }

        _icon.Data = string.IsNullOrEmpty(Geometry)
            ? null
            : System.Windows.Media.Geometry.Parse(Geometry);
        UpdateChrome();
    }

    private void UpdateDropdownIndicator()
    {
        if (_chevron == null)
        {
            return;
        }

        _chevron.Visibility = HasDropdown ? Visibility.Visible : Visibility.Collapsed;
        _chevron.Stroke = _icon?.Stroke;
    }

    protected override void UpdateChrome()
    {
        if (_icon == null)
        {
            return;
        }

        if (IsAccent)
        {
            Background = new SolidColorBrush(IsPressedVisual ? AccentPressed : (IsHovered ? AccentHover : Accent));
            BorderBrush = IsKeyboardFocusedVisual ? Brushes.White : Brushes.Transparent;
            BorderThickness = new Thickness(IsKeyboardFocusedVisual ? 1.5 : 0);
            _icon.Stroke = new SolidColorBrush(AccentIcon);
            _icon.Fill = null;
            UpdateDropdownIndicator();
            return;
        }

        if (IsActive)
        {
            Background = new SolidColorBrush(Color.FromArgb(52, 76, 194, 255));
            BorderBrush = new SolidColorBrush(Color.FromArgb(175, 76, 194, 255));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(IconActive);
        }
        else if (IsPressedVisual)
        {
            Background = new SolidColorBrush(Color.FromArgb(55, 200, 200, 210));
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 200, 200, 210));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(IconDefault);
        }
        else if (IsHovered)
        {
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 200, 200, 210));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(Color.FromRgb(230, 230, 235));
        }
        else
        {
            Background = Brushes.Transparent;
            BorderBrush = Brushes.Transparent;
            BorderThickness = new Thickness(0);
            _icon.Stroke = new SolidColorBrush(IconDefault);
        }

        if (IsKeyboardFocusedVisual)
        {
            // Visible focus ring for keyboard users, on top of any
            // active/hover background.
            BorderBrush = new SolidColorBrush(Accent);
            BorderThickness = new Thickness(1.5);
        }

        _icon.Fill = null;
        UpdateDropdownIndicator();
    }
}
