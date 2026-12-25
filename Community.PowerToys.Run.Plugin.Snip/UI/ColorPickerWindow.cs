// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Modal custom-color picker for the annotation toolbar: HSV square + hue
/// bar, hex/RGB fields, preset palette and recent colors. Built from
/// borders/gradients only (no Slider/Button default styles), because it
/// opens on the snip STA thread where resolving the host application's
/// implicit styles across dispatchers is unsafe (same reason the inline
/// text box carries a local template).
/// </summary>
public sealed class ColorPickerWindow : Window
{
    private const double SquareWidth = 240;
    private const double SquareHeight = 170;

    private readonly Border _svHueLayer;
    private readonly Canvas _svOverlay;
    private readonly Ellipse _svMarker;
    private readonly Border _preview;
    private readonly TextBox _hexBox;
    private readonly TextBox _rBox;
    private readonly TextBox _gBox;
    private readonly TextBox _bBox;

    // Mutable brushes reused by RefreshFromHsv (fires per mouse move while
    // dragging): only their Color changes, so no new brush — and no
    // Background dependency-property change — per move.
    private readonly SolidColorBrush _svHueBrush = new SolidColorBrush(Colors.Black);
    private readonly SolidColorBrush _previewBrush = new SolidColorBrush(Colors.Black);

    private bool _updatingFields;

    private double _hue;
    private double _saturation;
    private double _value;

    public ColorPickerWindow(Color initial, IReadOnlyList<Color> recentColors, IReadOnlyList<Color> palette)
    {
        ArgumentNullException.ThrowIfNull(recentColors);
        ArgumentNullException.ThrowIfNull(palette);

        Title = Properties.Resources.color_picker_title;
        Width = 292;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(30, 30, 34));
        FontSize = 12;
        FluentSettingsTheme.ApplyDarkDialogChrome(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Alt) == 0)
            {
                SelectedColor = CurrentColor;
                DialogResult = true;
                Close();
                e.Handled = true;
            }
        };

        (_hue, _saturation, _value) = ColorMath.RgbToHsv(initial);

        var root = new StackPanel { Margin = new Thickness(16) };

        // Saturation/value square: hue base, white->transparent, transparent->black.
        _svHueLayer = new Border { Width = SquareWidth, Height = SquareHeight, Background = _svHueBrush };
        var svWhite = new Border
        {
            Width = SquareWidth,
            Height = SquareHeight,
            Background = new LinearGradientBrush(
                Colors.White,
                Color.FromArgb(0, 255, 255, 255),
                new Point(0, 0),
                new Point(1, 0)),
        };
        var svBlack = new Border
        {
            Width = SquareWidth,
            Height = SquareHeight,
            Background = new LinearGradientBrush(
                Color.FromArgb(0, 0, 0, 0),
                Colors.Black,
                new Point(0, 0),
                new Point(0, 1)),
        };
        _svMarker = new Ellipse
        {
            Width = 12,
            Height = 12,
            Stroke = Brushes.White,
            StrokeThickness = 2,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false,
        };
        _svOverlay = new Canvas { Width = SquareWidth, Height = SquareHeight, Background = Brushes.Transparent };
        _svOverlay.Children.Add(_svMarker);
        var svGrid = new Grid { Width = SquareWidth, Height = SquareHeight, Cursor = Cursors.Cross };
        svGrid.Children.Add(_svHueLayer);
        svGrid.Children.Add(svWhite);
        svGrid.Children.Add(svBlack);
        svGrid.Children.Add(_svOverlay);
        svGrid.MouseLeftButtonDown += (sender, e) =>
        {
            svGrid.CaptureMouse();
            PickSv(e.GetPosition(svGrid));
        };
        svGrid.MouseMove += (sender, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && svGrid.IsMouseCaptured)
            {
                PickSv(e.GetPosition(svGrid));
            }
        };
        svGrid.MouseLeftButtonUp += (sender, e) => svGrid.ReleaseMouseCapture();
        root.Children.Add(svGrid);

        // Hue bar.
        var hueBar = new Border
        {
            Width = SquareWidth,
            Height = 16,
            Margin = new Thickness(0, 10, 0, 0),
            Cursor = Cursors.Hand,
            Background = HueGradient(),
        };
        hueBar.MouseLeftButtonDown += (sender, e) =>
        {
            hueBar.CaptureMouse();
            PickHue(e.GetPosition(hueBar).X);
        };
        hueBar.MouseMove += (sender, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && hueBar.IsMouseCaptured)
            {
                PickHue(e.GetPosition(hueBar).X);
            }
        };
        hueBar.MouseLeftButtonUp += (sender, e) => hueBar.ReleaseMouseCapture();
        root.Children.Add(hueBar);

        // Preview + hex/RGB fields.
        _preview = new Border
        {
            Width = 44,
            Height = 30,
            Background = _previewBrush,
            CornerRadius = new CornerRadius(4),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
        };
        _hexBox = Field(76);
        _rBox = Field(40);
        _gBox = Field(40);
        _bBox = Field(40);
        _hexBox.TextChanged += (sender, e) =>
        {
            if (!_updatingFields)
            {
                var parsed = SnipSettings.ParseColorHexOrDefault(_hexBox.Text, Colors.Transparent);
                if (parsed != Colors.Transparent)
                {
                    SetColor(parsed, updateHex: false);
                }
            }
        };
        foreach (var box in new[] { _rBox, _gBox, _bBox })
        {
            box.TextChanged += (sender, e) =>
            {
                if (!_updatingFields
                    && byte.TryParse(_rBox.Text, out byte r)
                    && byte.TryParse(_gBox.Text, out byte g)
                    && byte.TryParse(_bBox.Text, out byte b))
                {
                    SetColor(Color.FromRgb(r, g, b), updateRgb: false);
                }
            };
        }

        var fields = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 12, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        fields.Children.Add(_preview);
        fields.Children.Add(Labeled("#", _hexBox));
        fields.Children.Add(Labeled("R", _rBox));
        fields.Children.Add(Labeled("G", _gBox));
        fields.Children.Add(Labeled("B", _bBox));
        root.Children.Add(fields);

        if (palette.Count > 0)
        {
            root.Children.Add(SwatchRow(Properties.Resources.color_picker_palette, palette));
        }

        if (recentColors.Count > 0)
        {
            root.Children.Add(SwatchRow(Properties.Resources.color_picker_recent, recentColors));
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        buttons.Children.Add(DialogButton(Properties.Resources.settings_cancel, accent: false, () =>
        {
            DialogResult = false;
            Close();
        }));
        buttons.Children.Add(DialogButton(Properties.Resources.color_picker_ok, accent: true, () =>
        {
            SelectedColor = CurrentColor;
            DialogResult = true;
            Close();
        }));
        root.Children.Add(buttons);

        Content = root;
        RefreshFromHsv();
    }

    /// <summary>The picked color; valid when the dialog returns true.</summary>
    public Color SelectedColor { get; private set; }

    private Color CurrentColor => ColorMath.HsvToRgb(_hue, _saturation, _value);

    private static LinearGradientBrush HueGradient()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++)
        {
            brush.GradientStops.Add(new GradientStop(ColorMath.HsvToRgb(i * 60, 1, 1), i / 6.0));
        }

        return brush;
    }

    private void PickSv(Point p)
    {
        _saturation = Math.Clamp(p.X / SquareWidth, 0, 1);
        _value = 1 - Math.Clamp(p.Y / SquareHeight, 0, 1);
        RefreshFromHsv();
    }

    private void PickHue(double x)
    {
        _hue = Math.Clamp(x / SquareWidth, 0, 1) * 360;
        RefreshFromHsv();
    }

    private void SetColor(Color color, bool updateHex = true, bool updateRgb = true)
    {
        (_hue, _saturation, _value) = ColorMath.RgbToHsv(color);
        RefreshFromHsv(updateHex, updateRgb);
    }

    private void RefreshFromHsv(bool updateHex = true, bool updateRgb = true)
    {
        var color = CurrentColor;
        _svHueBrush.Color = ColorMath.HsvToRgb(_hue, 1, 1);
        Canvas.SetLeft(_svMarker, (_saturation * SquareWidth) - 6);
        Canvas.SetTop(_svMarker, ((1 - _value) * SquareHeight) - 6);
        _previewBrush.Color = color;

        _updatingFields = true;
        try
        {
            if (updateHex)
            {
                _hexBox.Text = SnipSettings.FormatColorHex(color)[1..];
            }

            if (updateRgb)
            {
                _rBox.Text = color.R.ToString(CultureInfo.InvariantCulture);
                _gBox.Text = color.G.ToString(CultureInfo.InvariantCulture);
                _bBox.Text = color.B.ToString(CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            _updatingFields = false;
        }
    }

    private UIElement SwatchRow(string label, IReadOnlyList<Color> colors)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(190, 190, 196)),
            Margin = new Thickness(0, 0, 0, 6),
        });
        var row = new WrapPanel { Width = SquareWidth };
        foreach (var color in colors)
        {
            var chip = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(color),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = SnipSettings.FormatColorHex(color),
            };
            var captured = color;
            chip.MouseLeftButtonDown += (sender, e) =>
            {
                SetColor(captured);
                e.Handled = true;
            };
            row.Children.Add(chip);
        }

        stack.Children.Add(row);
        return stack;
    }

    private static UIElement Labeled(string label, TextBox box)
    {
        var stack = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(190, 190, 196)),
            FontSize = 10,
            Margin = new Thickness(0, 0, 0, 2),
        });
        stack.Children.Add(box);
        return stack;
    }

    private static TextBox Field(double width)
    {
        return new TextBox
        {
            Width = width,
            Height = 26,
            FontSize = 12,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(45, 45, 50)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 2, 4, 2),
            FocusVisualStyle = null,
            Style = CreateFieldStyle(),
        };
    }

    private static Border DialogButton(string text, bool accent, Action onClick)
    {
        var button = new Border
        {
            MinWidth = 84,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(accent ? Color.FromRgb(76, 194, 255) : Color.FromRgb(72, 72, 80)),
            Background = new SolidColorBrush(accent ? Color.FromRgb(76, 194, 255) : Color.FromRgb(50, 50, 55)),
            Child = new TextBlock
            {
                Text = text,
                FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush(accent ? Color.FromRgb(0, 27, 46) : Color.FromRgb(245, 245, 247)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var hoverBg = new SolidColorBrush(accent ? Color.FromRgb(96, 205, 255) : Color.FromRgb(59, 59, 65));
        var normalBg = (SolidColorBrush)button.Background;
        var pressedBg = new SolidColorBrush(accent ? Color.FromRgb(59, 180, 242) : Color.FromRgb(42, 42, 47));
        button.MouseEnter += (_, _) => button.Background = hoverBg;
        button.MouseLeave += (_, _) => button.Background = normalBg;
        button.MouseLeftButtonDown += (_, _) => button.Background = pressedBg;
        button.MouseLeftButtonUp += (sender, e) =>
        {
            button.Background = normalBg;
            onClick();
            e.Handled = true;
        };
        return button;
    }

    /// <summary>Thread-local TextBox template; see the class remarks.</summary>
    private static Style CreateFieldStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'>"
            + "<Border x:Name='Chrome' Background='{TemplateBinding Background}' "
            + "BorderBrush='{TemplateBinding BorderBrush}' "
            + "BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='6' "
            + "Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>"
            + "<Border x:Name='PART_ContentHost' Background='Transparent' SnapsToDevicePixels='True'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsKeyboardFocused' Value='True'>"
            + "<Setter TargetName='Chrome' Property='BorderBrush' Value='#FF4CC2FF'/>"
            + "</Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        var style = new Style(typeof(TextBox));
        style.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml)));
        return style;
    }
}
