// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

using Microsoft.Win32;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// WinUI 3 / PowerToys Settings-inspired Fluent theme tokens and control builders for WPF.
/// </summary>
internal sealed class FluentSettingsTheme
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwcpRound = 2;

    /// <summary>Unified Fluent 2 typography stack shared across all Snip windows and dialogs.</summary>
    public static readonly FontFamily BodyFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");

    private static readonly SolidColorBrush DarkDialogBg = Freeze("#1E1E22");
    private static readonly SolidColorBrush DarkDialogFg = Freeze("#F5F5F7");

    // Control templates are identical for every control of a kind under one
    // theme, but each is built by XamlReader.Parse. Cache one per kind per
    // theme instance instead of parsing ~60 times to open the settings page;
    // ControlTemplate is designed for sharing, trigger state is per control.
    private ControlTemplate? _toggleTemplate;
    private ControlTemplate? _textBoxTemplate;
    private ControlTemplate? _primaryButtonTemplate;
    private ControlTemplate? _secondaryButtonTemplate;

    private FluentSettingsTheme(bool isDark, bool isHighContrast = false)
    {
        IsDark = isDark;
        IsHighContrast = isHighContrast;
        if (isHighContrast)
        {
            // Windows high-contrast themes define their own palette; using
            // the Fluent hex tokens would fight it (e.g. light text on the
            // HC white background). Map every token to the matching system
            // color so the window follows the user's HC theme exactly.
            CanvasBg = SystemColors.WindowBrush;
            NavPaneBg = SystemColors.WindowBrush;
            NavItemHover = SystemColors.ControlBrush;
            NavItemActive = SystemColors.HighlightBrush;
            CardBg = SystemColors.WindowBrush;
            CardBorder = SystemColors.WindowTextBrush;
            SubCardBg = SystemColors.WindowBrush;
            TextPrimary = SystemColors.WindowTextBrush;
            TextSecondary = SystemColors.WindowTextBrush;
            TextTertiary = SystemColors.GrayTextBrush;
            Accent = SystemColors.HighlightBrush;
            AccentHover = SystemColors.HighlightBrush;
            AccentPressed = SystemColors.HighlightBrush;
            AccentText = SystemColors.HighlightTextBrush;
            ControlBg = SystemColors.WindowBrush;
            ControlHoverBg = SystemColors.ControlBrush;
            ControlBorder = SystemColors.WindowTextBrush;
            FooterBg = SystemColors.WindowBrush;
            ToggleOffFill = SystemColors.WindowBrush;
            ToggleOffBorder = SystemColors.WindowTextBrush;
            ToggleOffKnob = SystemColors.WindowTextBrush;
            BadgeBg = SystemColors.ControlBrush;

            // Hover/pressed backgrounds are Control/Highlight brushes in
            // HC; their text must be the paired system colors, not
            // WindowText (which can be invisible on Highlight).
            HoverText = SystemColors.ControlTextBrush;
            PressedText = SystemColors.HighlightTextBrush;
            SuccessText = SystemColors.WindowTextBrush;
            ErrorText = SystemColors.WindowTextBrush;
            WarningText = SystemColors.WindowTextBrush;
            return;
        }

        if (isDark)
        {
            CanvasBg = Freeze("#202020");
            NavPaneBg = Freeze("#202020");
            NavItemHover = Freeze("#2D2D32");
            NavItemActive = Freeze("#2F2F36");
            CardBg = Freeze("#2B2B2F");
            CardBorder = Freeze("#3A3A40");
            SubCardBg = Freeze("#242428");
            TextPrimary = Freeze("#F5F5F7");
            TextSecondary = Freeze("#A8A8B3");
            TextTertiary = Freeze("#84848F");
            Accent = Freeze("#4CC2FF");
            AccentHover = Freeze("#60CDFF");
            AccentPressed = Freeze("#3BB4F2");
            AccentText = Freeze("#001B2E");
            ControlBg = Freeze("#323237");
            ControlHoverBg = Freeze("#3B3B41");
            ControlBorder = Freeze("#484850");
            FooterBg = Freeze("#1B1B1E");
            ToggleOffFill = Freeze("#2B2B2F");
            ToggleOffBorder = Freeze("#8C8C96");
            ToggleOffKnob = Freeze("#C8C8D0");
            BadgeBg = Freeze("#34343B");
            HoverText = TextPrimary;
            PressedText = TextPrimary;
            SuccessText = Freeze("#6CCB5F");
            ErrorText = Freeze("#FF99A4");
            WarningText = Freeze("#FCE100");
        }
        else
        {
            CanvasBg = Freeze("#F3F3F3");
            NavPaneBg = Freeze("#F3F3F3");
            NavItemHover = Freeze("#E8E8EC");
            NavItemActive = Freeze("#EAEAEF");
            CardBg = Freeze("#FFFFFF");
            CardBorder = Freeze("#E5E5EA");
            SubCardBg = Freeze("#F9F9FB");
            TextPrimary = Freeze("#1B1B1F");
            TextSecondary = Freeze("#5F5F69");
            TextTertiary = Freeze("#7E7E88");
            Accent = Freeze("#0067C0");
            AccentHover = Freeze("#1975C5");
            AccentPressed = Freeze("#0056A3");
            AccentText = Freeze("#FFFFFF");
            ControlBg = Freeze("#FFFFFF");
            ControlHoverBg = Freeze("#F7F7FA");
            ControlBorder = Freeze("#D1D1D8");
            FooterBg = Freeze("#EDEDEF");
            ToggleOffFill = Freeze("#F5F5F7");
            ToggleOffBorder = Freeze("#868690");
            ToggleOffKnob = Freeze("#5E5E68");
            BadgeBg = Freeze("#E6E6EB");
            HoverText = TextPrimary;
            PressedText = TextPrimary;
            SuccessText = Freeze("#0F7B0F");
            ErrorText = Freeze("#C42B1C");
            WarningText = Freeze("#9D5D00");
        }
    }

    public bool IsDark { get; }

    /// <summary>True when Windows high contrast is on; tokens are system colors.</summary>
    public bool IsHighContrast { get; }

    public SolidColorBrush CanvasBg { get; }

    public SolidColorBrush NavPaneBg { get; }

    public SolidColorBrush NavItemHover { get; }

    public SolidColorBrush NavItemActive { get; }

    public SolidColorBrush CardBg { get; }

    public SolidColorBrush CardBorder { get; }

    public SolidColorBrush SubCardBg { get; }

    public SolidColorBrush TextPrimary { get; }

    public SolidColorBrush TextSecondary { get; }

    public SolidColorBrush TextTertiary { get; }

    public SolidColorBrush Accent { get; }

    public SolidColorBrush AccentHover { get; }

    public SolidColorBrush AccentPressed { get; }

    public SolidColorBrush AccentText { get; }

    public SolidColorBrush ControlBg { get; }

    public SolidColorBrush ControlHoverBg { get; }

    public SolidColorBrush ControlBorder { get; }

    public SolidColorBrush FooterBg { get; }

    public SolidColorBrush ToggleOffFill { get; }

    public SolidColorBrush ToggleOffBorder { get; }

    public SolidColorBrush ToggleOffKnob { get; }

    public SolidColorBrush BadgeBg { get; }

    /// <summary>Text on hover backgrounds (paired system color in high contrast).</summary>
    public SolidColorBrush HoverText { get; }

    /// <summary>Text on pressed backgrounds (paired system color in high contrast).</summary>
    public SolidColorBrush PressedText { get; }

    public SolidColorBrush SuccessText { get; }

    public SolidColorBrush ErrorText { get; }

    public SolidColorBrush WarningText { get; }

    public static FluentSettingsTheme Detect()
    {
        if (SystemParameters.HighContrast)
        {
            // IsDark only drives the header icon / DWM chrome here; pick it
            // from the HC window color so both stay readable.
            var window = SystemColors.WindowColor;
            bool dark = (window.R + window.G + window.B) < 384;
            return new FluentSettingsTheme(dark, isHighContrast: true);
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return new FluentSettingsTheme(isDark: value == 0);
            }
        }
        catch (Exception)
        {
            // Fall back to light theme when registry personalization key is unavailable.
        }

        return new FluentSettingsTheme(isDark: false);
    }

    public void ApplyWindowChrome(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.Background = CanvasBg;
        window.Foreground = TextPrimary;

        void ApplyDwm()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int dark = IsDark ? 1 : 0;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            int corner = DwmwcpRound;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            if (!IsHighContrast)
            {
                Color c = CanvasBg.Color;
                int captionColor = c.R | (c.G << 8) | (c.B << 16);
                _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            ApplyDwm();
        }
        else
        {
            window.SourceInitialized += (_, _) => ApplyDwm();
        }
    }

    /// <summary>
    /// Applies Fluent 2 dark dialog chrome (surface, typography, DWM dark mode,
    /// rounded corners, and caption color). Safe on the dedicated snip STA.
    /// </summary>
    public static void ApplyDarkDialogChrome(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.Background = DarkDialogBg;
        window.Foreground = DarkDialogFg;
        window.FontFamily = BodyFont;
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;

        void ApplyDwm()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int dark = 1;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            int corner = DwmwcpRound;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            Color c = DarkDialogBg.Color;
            int captionColor = c.R | (c.G << 8) | (c.B << 16);
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            ApplyDwm();
        }
        else
        {
            window.SourceInitialized += (_, _) => ApplyDwm();
        }
    }

    public CheckBox CreateToggleSwitch(string? accessibleName = null)
    {
        var check = new CheckBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = _toggleTemplate ??= CreateToggleTemplate(),
        };
        if (!string.IsNullOrEmpty(accessibleName))
        {
            System.Windows.Automation.AutomationProperties.SetName(check, accessibleName);
        }

        return check;
    }

    public TextBox CreateTextBox(string? text = null, bool readOnly = false)
    {
        var box = new TextBox
        {
            Text = text ?? string.Empty,
            IsReadOnly = readOnly,
            MinHeight = 32,
            Padding = new Thickness(10, 5, 10, 5),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ControlBg,
            Foreground = TextPrimary,
            CaretBrush = TextPrimary,
            BorderBrush = ControlBorder,
            BorderThickness = new Thickness(1),
            Template = _textBoxTemplate ??= CreateTextBoxTemplate(Accent),
        };
        return box;
    }

    public ComboBox CreateComboBox()
    {
        var combo = new ComboBox
        {
            MinHeight = 32,
            MinWidth = 170,
            Padding = new Thickness(10, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ControlBg,
            Foreground = TextPrimary,
            BorderBrush = ControlBorder,
            BorderThickness = new Thickness(1),
        };
        ApplyComboItemStyle(combo);
        return combo;
    }

    public Button CreatePrimaryButton(string text)
        => new Button
        {
            Content = text,
            Height = 32,
            MinWidth = 88,
            Padding = new Thickness(16, 0, 16, 0),
            FontWeight = FontWeights.SemiBold,
            Foreground = AccentText,
            Background = Accent,
            BorderBrush = Accent,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = _primaryButtonTemplate ??= CreateButtonTemplate(AccentHover, AccentPressed, AccentText, AccentText),
        };

    public Button CreateSecondaryButton(string text)
        => new Button
        {
            Content = text,
            Height = 32,
            MinWidth = 76,
            Padding = new Thickness(12, 0, 12, 0),
            Foreground = TextPrimary,
            Background = ControlBg,
            BorderBrush = ControlBorder,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = _secondaryButtonTemplate ??= CreateButtonTemplate(ControlHoverBg, NavItemActive, HoverText, PressedText),
        };

    public Border CreateSettingsCard(params UIElement[] children)
    {
        var stack = new StackPanel();
        foreach (var child in children)
        {
            stack.Children.Add(child);
        }

        return new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 4),
            Child = stack,
        };
    }

    public UIElement CreateSettingsRow(
        string? glyph,
        string title,
        UIElement control,
        string? description = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (!string.IsNullOrEmpty(glyph))
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16,
                Foreground = TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0),
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.Normal,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap,
        };
        textStack.Children.Add(titleBlock);

        // Screen readers announce the row title for the control; without
        // this a toggle/textbox is just "check box" / "edit".
        System.Windows.Automation.AutomationProperties.SetLabeledBy(control, titleBlock);
        if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(control)))
        {
            System.Windows.Automation.AutomationProperties.SetName(control, title);
        }

        if (!string.IsNullOrEmpty(description))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        if (control is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Center;
            fe.Margin = new Thickness(16, 0, 0, 0);
        }

        Grid.SetColumn(control, 2);
        grid.Children.Add(control);
        return grid;
    }

    public TextBlock CreateSectionTitle(string title)
        => new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Margin = new Thickness(2, 12, 0, 6),
        };

    public TextBlock CreateFieldLabel(string text)
        => new TextBlock
        {
            Text = text,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 5),
        };

    public TextBlock CreateHint(string text)
        => new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextSecondary,
            FontSize = 12,
            Margin = new Thickness(0, 5, 0, 0),
        };

    private static SolidColorBrush Freeze(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void ApplyComboItemStyle(ComboBox combo)
    {
        var itemStyle = new Style(typeof(ComboBoxItem));
        itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, TextPrimary));
        itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, ControlBg));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 6, 10, 6)));
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Control.BackgroundProperty, NavItemHover));
        hoverTrigger.Setters.Add(new Setter(Control.ForegroundProperty, HoverText));
        itemStyle.Triggers.Add(hoverTrigger);
        combo.ItemContainerStyle = itemStyle;
    }

    private ControlTemplate CreateToggleTemplate()
    {
        string onFill = Accent.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string onHover = AccentHover.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string onKnob = AccentText.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string offFill = ToggleOffFill.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string offBorder = ToggleOffBorder.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string offKnob = ToggleOffKnob.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);

        string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='CheckBox'>"
            + "<Grid Background='Transparent'>"
            + $"<Border x:Name='track' Width='40' Height='20' CornerRadius='10' Background='{offFill}' BorderBrush='{offBorder}' BorderThickness='1.2'>"
            + $"<Ellipse x:Name='knob' Width='12' Height='12' Fill='{offKnob}' HorizontalAlignment='Left' VerticalAlignment='Center' Margin='3,0,0,0'/>"
            + "</Border>"
            + "</Grid>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsChecked' Value='True'>"
            + $"<Setter TargetName='track' Property='Background' Value='{onFill}'/>"
            + $"<Setter TargetName='track' Property='BorderBrush' Value='{onFill}'/>"
            + $"<Setter TargetName='knob' Property='Fill' Value='{onKnob}'/>"
            + "<Setter TargetName='knob' Property='HorizontalAlignment' Value='Right'/>"
            + "<Setter TargetName='knob' Property='Margin' Value='0,0,3,0'/>"
            + "</Trigger>"
            + "<MultiTrigger>"
            + "<MultiTrigger.Conditions>"
            + "<Condition Property='IsChecked' Value='True'/>"
            + "<Condition Property='IsMouseOver' Value='True'/>"
            + "</MultiTrigger.Conditions>"
            + $"<Setter TargetName='track' Property='Background' Value='{onHover}'/>"
            + $"<Setter TargetName='track' Property='BorderBrush' Value='{onHover}'/>"
            + "</MultiTrigger>"
            + "<Trigger Property='IsEnabled' Value='False'>"
            + "<Setter TargetName='track' Property='Opacity' Value='0.45'/>"
            + "</Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate CreateTextBoxTemplate(SolidColorBrush focusBorder)
    {
        string focus = focusBorder.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'>"
            + "<Border x:Name='chrome' CornerRadius='6' Background='{TemplateBinding Background}'"
            + " BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}'"
            + " SnapsToDevicePixels='True'>"
            + "<ScrollViewer x:Name='PART_ContentHost' Margin='0' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsKeyboardFocused' Value='True'>"
            + $"<Setter TargetName='chrome' Property='BorderBrush' Value='{focus}'/>"
            + "</Trigger>"
            + "<Trigger Property='IsEnabled' Value='False'>"
            + "<Setter TargetName='chrome' Property='Opacity' Value='0.55'/>"
            + "</Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate CreateButtonTemplate(
        SolidColorBrush hoverBg,
        SolidColorBrush pressedBg,
        SolidColorBrush hoverText,
        SolidColorBrush pressedText)
    {
        string hover = hoverBg.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string pressed = pressedBg.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string hoverFg = hoverText.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string pressedFg = pressedText.Color.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>"
            + "<Border x:Name='chrome' CornerRadius='6' Background='{TemplateBinding Background}'"
            + " BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}'"
            + " Padding='{TemplateBinding Padding}'>"
            + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + $"<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='chrome' Property='Background' Value='{hover}'/><Setter Property='Foreground' Value='{hoverFg}'/></Trigger>"
            + $"<Trigger Property='IsPressed' Value='True'><Setter TargetName='chrome' Property='Background' Value='{pressed}'/><Setter Property='Foreground' Value='{pressedFg}'/></Trigger>"
            + "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='chrome' Property='Opacity' Value='0.45'/></Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static class NativeMethods
    {
        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
