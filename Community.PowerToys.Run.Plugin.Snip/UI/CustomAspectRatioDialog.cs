// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Small modal prompt for a custom selection aspect ratio ("21:9").
/// Opened by right-clicking (or Shift+Enter on) the toolbar ratio chip;
/// Enter confirms, Escape cancels, and invalid input keeps the dialog
/// open with a hint instead of applying a ratio the geometry layer
/// would reject. Controls carry local templates: this dialog opens on
/// the snip STA, where resolving the host application's implicit
/// Fluent styles across dispatchers is unsafe (same reason the inline
/// text box and the help panel avoid stock controls).
/// </summary>
public sealed class CustomAspectRatioDialog : Window
{
    // Frozen: static brushes are created on whichever thread first
    // touches the type and then used on the snip STA; an unfrozen
    // Freezable cannot cross dispatchers.
    private static readonly Brush HintBrush = CreateFrozenBrush(Color.FromRgb(170, 170, 178));
    private static readonly Brush InvalidBrush = CreateFrozenBrush(Color.FromRgb(255, 120, 120));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly TextBox _input;
    private readonly TextBlock _hint;
    private readonly Button _okButton;
    private readonly Point? _anchor;

    /// <param name="initialLabel">Current custom ratio label, pre-filled and selected.</param>
    /// <param name="anchor">
    /// Screen DIP point (the ratio chip's center) to open near; null
    /// centers on the owner. Centering on the fullscreen multi-monitor
    /// overlay owner lands on a bezel or the wrong monitor.
    /// </param>
    public CustomAspectRatioDialog(string initialLabel, Point? anchor = null)
    {
        _anchor = anchor;
        Title = Properties.Resources.aspect_custom_title;
        Width = 300;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = anchor == null
            ? WindowStartupLocation.CenterOwner
            : WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(30, 30, 34));
        Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 247));
        FontSize = 13;
        FluentSettingsTheme.ApplyDarkDialogChrome(this);

        _input = new TextBox
        {
            Text = initialLabel,
            FontSize = 15,
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Color.FromRgb(50, 50, 55)),
            Foreground = Foreground,
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)),
            CaretBrush = Foreground,
            Style = CreateLocalTextBoxStyle(),
        };
        AutomationProperties.SetName(_input, Properties.Resources.aspect_custom_title);
        AutomationProperties.SetHelpText(_input, Properties.Resources.aspect_custom_hint);
        _input.TextChanged += (_, _) => Validate();
        _input.KeyDown += OnInputKeyDown;

        _hint = new TextBlock
        {
            Text = Properties.Resources.aspect_custom_hint,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };

        // Announce the invalid-input hint; the red text alone is
        // invisible to a screen-reader user pressing Enter.
        AutomationProperties.SetLiveSetting(_hint, AutomationLiveSetting.Polite);

        _okButton = new Button
        {
            Content = "OK",
            MinWidth = 72,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            FontWeight = FontWeights.SemiBold,
            IsDefault = true,
            Style = CreateLocalPrimaryButtonStyle(),
        };
        _okButton.Click += (_, _) => Accept();

        var cancelButton = new Button
        {
            Content = Properties.Resources.common_cancel,
            MinWidth = 72,
            Padding = new Thickness(12, 5, 12, 5),
            IsCancel = true,
            Style = CreateLocalSecondaryButtonStyle(),
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(_okButton);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = Properties.Resources.aspect_custom_title,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
        });
        root.Children.Add(_input);
        root.Children.Add(_hint);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            PositionNearAnchor();
            _input.Focus();
            _input.SelectAll();
            Validate();
        };
    }

    /// <summary>Parsed ratio value; valid only when the dialog returned true.</summary>
    public double Ratio { get; private set; }

    /// <summary>Normalized "W:H" label; valid only when the dialog returned true.</summary>
    public string RatioLabel { get; private set; } = string.Empty;

    private void PositionNearAnchor()
    {
        if (_anchor is not Point anchor)
        {
            return;
        }

        // Below the chip, clamped inside the owner (the overlay spans
        // the virtual desktop, so its bounds are the usable area).
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double left = anchor.X - (width / 2);
        double top = anchor.Y + 24;
        if (Owner != null)
        {
            left = Math.Clamp(left, Owner.Left + 8, Math.Max(Owner.Left + 8, Owner.Left + Owner.Width - width - 8));
            top = Math.Clamp(top, Owner.Top + 8, Math.Max(Owner.Top + 8, Owner.Top + Owner.Height - ActualHeight - 8));
        }

        Left = left;
        Top = top;
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // Plain/Ctrl+Enter accepts once: a held Shift+Enter on the
            // aspect chip opened this dialog and its auto-repeats then
            // accepted the pre-filled label before the user saw it,
            // and Shift+Enter is not an accept chord here either.
            if (!e.IsRepeat
                && (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
            {
                Accept();
            }

            e.Handled = true;
        }
    }

    private bool Validate()
    {
        bool valid = SelectionGeometry.TryParseCustomRatio(_input.Text, out _, out _);
        _okButton.IsEnabled = valid;
        bool neutral = valid || string.IsNullOrWhiteSpace(_input.Text);
        _hint.Text = neutral
            ? Properties.Resources.aspect_custom_hint
            : Properties.Resources.aspect_custom_invalid;
        _hint.Foreground = neutral ? HintBrush : InvalidBrush;
        return valid;
    }

    private void Accept()
    {
        if (!SelectionGeometry.TryParseCustomRatio(_input.Text, out double ratio, out string label))
        {
            Validate();
            return;
        }

        Ratio = ratio;
        RatioLabel = label;
        DialogResult = true;
        Close();
    }

    private static Style CreateLocalTextBoxStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'>"
            + "<Border x:Name='Chrome' Background='{TemplateBinding Background}' "
            + "BorderBrush='{TemplateBinding BorderBrush}' "
            + "BorderThickness='1' CornerRadius='6' "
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

    private static Style CreateLocalPrimaryButtonStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>"
            + "<Border x:Name='Chrome' Background='#FF4CC2FF' BorderBrush='#FF4CC2FF' "
            + "BorderThickness='1' CornerRadius='6' Padding='{TemplateBinding Padding}' "
            + "SnapsToDevicePixels='True'>"
            + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsMouseOver' Value='True'>"
            + "<Setter TargetName='Chrome' Property='Background' Value='#FF60CDFF'/>"
            + "<Setter TargetName='Chrome' Property='BorderBrush' Value='#FF60CDFF'/>"
            + "</Trigger>"
            + "<Trigger Property='IsPressed' Value='True'>"
            + "<Setter TargetName='Chrome' Property='Background' Value='#FF3BB4F2'/>"
            + "<Setter TargetName='Chrome' Property='BorderBrush' Value='#FF3BB4F2'/>"
            + "</Trigger>"
            + "<Trigger Property='IsKeyboardFocused' Value='True'>"
            + "<Setter TargetName='Chrome' Property='BorderBrush' Value='#FFF5F5F7'/>"
            + "</Trigger>"
            + "<Trigger Property='IsEnabled' Value='False'>"
            + "<Setter TargetName='Chrome' Property='Opacity' Value='0.45'/>"
            + "</Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        style.Setters.Add(new Setter(Control.ForegroundProperty, CreateFrozenBrush(Color.FromRgb(0, 27, 46))));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml)));
        return style;
    }

    private static Style CreateLocalSecondaryButtonStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>"
            + "<Border x:Name='Chrome' Background='#FF323237' BorderBrush='#40FFFFFF' "
            + "BorderThickness='1' CornerRadius='6' Padding='{TemplateBinding Padding}' "
            + "SnapsToDevicePixels='True'>"
            + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsMouseOver' Value='True'>"
            + "<Setter TargetName='Chrome' Property='Background' Value='#FF3B3B41'/>"
            + "</Trigger>"
            + "<Trigger Property='IsPressed' Value='True'>"
            + "<Setter TargetName='Chrome' Property='Background' Value='#FF2A2A2F'/>"
            + "</Trigger>"
            + "<Trigger Property='IsKeyboardFocused' Value='True'>"
            + "<Setter TargetName='Chrome' Property='BorderBrush' Value='#FF4CC2FF'/>"
            + "</Trigger>"
            + "<Trigger Property='IsEnabled' Value='False'>"
            + "<Setter TargetName='Chrome' Property='Opacity' Value='0.45'/>"
            + "</Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        style.Setters.Add(new Setter(Control.ForegroundProperty, CreateFrozenBrush(Color.FromRgb(245, 245, 247))));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml)));
        return style;
    }
}
