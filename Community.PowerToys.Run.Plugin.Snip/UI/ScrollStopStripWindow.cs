// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Tiny always-on-top stop strip shown during scroll capture. Separate HWND from
/// the snip overlay so it stays visible while the overlay is session-hidden for Edge.
/// </summary>
public sealed class ScrollStopStripWindow : Window
{
    private readonly TextBlock _title;
    private readonly TextBlock _tip;
    private readonly Button _stopButton;
    private readonly bool _isGifRecording;
    private bool _closing;
    private bool _paused;
    private bool _hotkeyConflict;
    private bool _uipi;
    private int _tileCount;

    public event Action? StopClicked;

    public ScrollStopStripWindow(bool isGifRecording = false)
    {
        _isGifRecording = isGifRecording;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        _title = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 250)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };

        _stopButton = new Button
        {
            Content = Properties.Resources.scroll_stop_button,
            Padding = new Thickness(14, 6, 14, 6),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            Foreground = new SolidColorBrush(Color.FromRgb(255, 255, 255)),
            Background = new SolidColorBrush(Color.FromRgb(220, 70, 70)),
            BorderThickness = new Thickness(0),
            Focusable = false,
            FocusVisualStyle = null,
            Style = CreateFlatButtonStyle(),
        };
        _stopButton.Click += (sender, e) =>
        {
            e.Handled = true;
            StopClicked?.Invoke();
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(_title);
        row.Children.Add(_stopButton);

        _tip = new TextBlock
        {
            Text = Properties.Resources.scroll_stop_strip_tip,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 220, 220, 230)),
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
        };

        var stack = new StackPanel { Orientation = Orientation.Vertical };
        stack.Children.Add(row);
        stack.Children.Add(_tip);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(235, 18, 18, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 100, 180, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.5,
            },
            Child = stack,
        };

        SetTileCount(0);
    }

    public void SetTileCount(int tileCount)
    {
        _tileCount = Math.Max(0, tileCount);
        RefreshTitleAndTip();
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        RefreshTitleAndTip();
    }

    public void SetHotkeyConflictHint(bool conflict)
    {
        _hotkeyConflict = conflict;
        RefreshTitleAndTip();
    }

    private void RefreshTitleAndTip()
    {
        if (_isGifRecording)
        {
            _title.Text = Properties.Resources.gif_recording;
            _tip.Text = _hotkeyConflict ? Properties.Resources.scroll_stop_strip_conflict_tip : Properties.Resources.gif_stop_strip_tip;
            return;
        }

        string count = _tileCount > 0
            ? "  " + _tileCount.ToString(CultureInfo.CurrentCulture)
            : string.Empty;

        if (_paused)
        {
            _title.Text = Properties.Resources.scroll_hint_paused + count;
            _tip.Text = Properties.Resources.scroll_stop_strip_paused_tip;
            _tip.Foreground = new SolidColorBrush(Color.FromRgb(255, 196, 96));
            return;
        }

        _title.Text = _tileCount <= 0
            ? Properties.Resources.scroll_hint_title
            : Properties.Resources.scroll_hint_title + "  " + _tileCount.ToString(CultureInfo.CurrentCulture);

        if (_hotkeyConflict)
        {
            _tip.Text = Properties.Resources.scroll_stop_strip_conflict_tip;
            _tip.Foreground = new SolidColorBrush(Color.FromRgb(255, 196, 96));
        }
        else if (_uipi)
        {
            _tip.Text = Properties.Resources.scroll_stop_strip_uipi_tip;
            _tip.Foreground = new SolidColorBrush(Color.FromRgb(255, 196, 96));
        }
        else
        {
            _tip.Text = Properties.Resources.scroll_stop_strip_tip;
            _tip.Foreground = new SolidColorBrush(Color.FromArgb(200, 220, 220, 230));
        }
    }

    /// <summary>
    /// Switch tip copy when the underlay is higher integrity than the plugin host (UIPI).
    /// </summary>
    public void SetUipiWarning(bool elevated)
    {
        _uipi = elevated;
        RefreshTitleAndTip();
    }

    /// <summary>
    /// Position near the top-center of the capture area (physical pixels → DIP).
    /// Uses the monitor under the capture center so mixed-DPI secondary screens stay aligned.
    /// Prefer this window's DPI after Show when available.
    /// </summary>
    public void PlaceNearCapture(Int32Rect capturePhysicalPx, double dpiScale)
    {
        int cx = capturePhysicalPx.X + (capturePhysicalPx.Width / 2);
        int cy = capturePhysicalPx.Y + (capturePhysicalPx.Height / 2);
        double scale = DpiCoordinateMapping.EffectiveDpiScaleAtPhysical(cx, cy, dpiScale);
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (dpi.DpiScaleX > 0.01)
            {
                // After Show, prefer this HWND's DPI (matches WPF layout on that monitor).
                scale = dpi.DpiScaleX;
            }
        }
        catch (Exception)
        {
            // Pre-Show / no composition target — keep monitor/caller scale.
        }

        double leftDip = capturePhysicalPx.X / scale;
        double topDip = capturePhysicalPx.Y / scale;
        double widthDip = capturePhysicalPx.Width / scale;

        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = Math.Max(DesiredSize.Width, 220);
        double h = Math.Max(DesiredSize.Height, 56);

        double vx = SystemParameters.VirtualScreenLeft;
        double vy = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        double left = leftDip + Math.Max(0, (widthDip - w) / 2);
        double top = topDip + 16;
        left = Math.Min(Math.Max(left, vx + 8), vx + vw - w - 8);
        top = Math.Min(Math.Max(top, vy + 8), vy + vh - h - 8);

        Left = left;
        Top = top;
        Width = w;
        Height = h;
    }

    public void SafeClose()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        try
        {
            Close();
        }
        catch (Exception)
        {
            // STA may already be shutting down.
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Keep the floating controls out of both screen-captured GIFs and scroll tiles.
        _ = Win32.SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, Win32.WdaExcludeFromCapture);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        base.OnClosed(e);
    }

    private static Style CreateFlatButtonStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>"
            + "<Border Background='{TemplateBinding Background}' CornerRadius='4' Padding='{TemplateBinding Padding}'>"
            + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
            + "</Border>"
            + "</ControlTemplate>";

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml)));
        return style;
    }
}
