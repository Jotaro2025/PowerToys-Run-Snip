// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;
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
    private static readonly Color Accent = Color.FromRgb(72, 210, 110);
    private static readonly Color AccentDark = Color.FromRgb(48, 175, 85);
    private static readonly Color IconDefault = Color.FromRgb(210, 210, 214);
    private static readonly Color IconActive = Color.FromRgb(230, 255, 236);

    private readonly Path _icon;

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
        Child = _icon;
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

    protected override void UpdateChrome()
    {
        if (_icon == null)
        {
            return;
        }

        if (IsAccent)
        {
            Background = new SolidColorBrush(IsPressedVisual ? AccentDark : Accent);
            BorderBrush = IsKeyboardFocusedVisual ? Brushes.White : Brushes.Transparent;
            BorderThickness = new Thickness(IsKeyboardFocusedVisual ? 1.5 : 0);
            _icon.Stroke = Brushes.White;
            _icon.Fill = null;
            return;
        }

        if (IsActive)
        {
            Background = new SolidColorBrush(Color.FromArgb(48, 72, 210, 110));
            BorderBrush = new SolidColorBrush(Color.FromArgb(150, 72, 210, 110));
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
    }
}
