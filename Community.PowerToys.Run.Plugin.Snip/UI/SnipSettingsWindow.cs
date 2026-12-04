// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Navigation;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.Win32;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Dedicated Snip settings window (General / Hotkey / Translate / About).
/// Code-built WPF to match other plugin dialogs; Translate tab folds engine fields.
/// </summary>
public sealed partial class SnipSettingsWindow : Window
{
    private const string GitHubUrl = "https://github.com/Jotaro2025/PowerToys-Run-Snip";

    private readonly SnipSettings _target;
    private readonly SnipSettings _draft;

    private TextBox _saveDir = null!;
    private CheckBox _copyAfter = null!;
    private CheckBox _autoSave = null!;
    private TextBox _delayMs = null!;
    private TextBox _scrollIntervalMs = null!;
    private TextBox _scrollMaxTiles = null!;
    private TextBox _hotkeyBox = null!;
    private TextBlock _hotkeyStatus = null!;
    private ComboBox _provider = null!;
    private TextBox _targetLang = null!;
    private CheckBox _translationCache = null!;
    private CheckBox _prewarmTranslator = null!;
    private TextBlock _translationCacheStatus = null!;
    private CheckBox _localApiEnabled = null!;
    private TextBox _localApiPort = null!;
    private TextBox _localApiToken = null!;
    private TextBox _localApiOrigins = null!;
    private TextBlock _localApiStatus = null!;
    private System.Windows.Shapes.Ellipse _localApiDot = null!;
    private TextBlock _localApiMetrics = null!;
    private TextBlock _localApiEndpoints = null!;
    private TextBlock _localApiFeedback = null!;
    private TextBlock _footerStatus = null!;
    private System.Windows.Threading.DispatcherTimer? _apiStatusTimer;
    private bool _suppressApiLiveApply;
    private bool _appliedOnce;
    private Border _firefoxNmtPanel = null!;
    private TextBox _fnmtModelDir = null!;
    private ComboBox _fnmtSourceLang = null!;
    private CheckBox _fnmtOfflineMode = null!;
    private TextBox _fnmtIdleUnload = null!;
    private StackPanel _fnmtInstalledPacksPanel = null!;
    private ComboBox _fnmtDownloadPair = null!;
    private Button _fnmtDownloadBtn = null!;
    private Button _fnmtRefreshPacksBtn = null!;
    private TextBlock _fnmtPackStatus = null!;
    private ComboBox _uiLanguage = null!;
    private ComboBox _ocrEngine = null!;
    private ComboBox _ocrBackend = null!;
    private CheckBox _prewarmOcr = null!;
    private ComboBox _windowsOcrLang = null!;
    private TabControl _tabs = null!;
    private bool _suppressLanguageChanged;

    public SnipSettingsWindow(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _target = settings;
        _draft = settings.Clone();

        Width = 640;
        MinWidth = 560;
        Height = 680;
        MinHeight = 500;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        BuildUi();
        LoadDraftIntoUi();
        UpdateTranslateVisibility();

        _apiStatusTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _apiStatusTimer.Tick += (_, _) => UpdateLocalApiStatus();
        _apiStatusTimer.Start();

        Closed += (_, _) =>
        {
            _apiStatusTimer?.Stop();
            if (DialogResult != true && !_appliedOnce)
            {
                LocalTranslationApi.Apply(_target);
            }
        };
    }

    /// <summary>Rebuilds chrome + tabs from current resource culture (live language switch).</summary>
    private void BuildUi()
    {
        var selectedTab = _tabs?.SelectedIndex ?? 0;

        Title = Properties.Resources.settings_window_title;

        var root = new DockPanel { LastChildFill = true };
        Content = root;

        // Footer: hairline separator + right-aligned actions.
        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xEA)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 12, 16, 14),
        };
        DockPanel.SetDock(footer, Dock.Bottom);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var cancel = SecondaryButton(Properties.Resources.settings_cancel);
        cancel.MinWidth = 96;
        cancel.Height = 32;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) =>
        {
            DialogResult = false;
            Close();
        };

        var apply = SecondaryButton(Properties.Resources.settings_apply);
        apply.MinWidth = 88;
        apply.Height = 32;
        apply.Margin = new Thickness(0, 0, 8, 0);
        apply.Click += (_, _) => OnSave(closeWindow: false);

        var save = PrimaryButton(Properties.Resources.settings_save);
        save.MinWidth = 96;
        save.Height = 32;
        save.IsDefault = true;
        save.Click += (_, _) => OnSave(closeWindow: true);

        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        buttons.Children.Add(save);

        _footerStatus = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(40, 125, 65)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var footerRow = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        footerRow.Children.Add(buttons);
        footerRow.Children.Add(_footerStatus);
        footer.Child = footerRow;
        root.Children.Add(footer);

        _tabs = new TabControl
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.White,
            Margin = new Thickness(6, 6, 6, 0),
        };
        _tabs.Items.Add(CreateTab(Properties.Resources.settings_tab_general, BuildGeneralTab()));
        _tabs.Items.Add(CreateTab(Properties.Resources.settings_tab_hotkey, BuildHotkeyTab()));
        _tabs.Items.Add(CreateTab(Properties.Resources.settings_tab_translate, BuildTranslateTab()));
        _tabs.Items.Add(CreateTab(Properties.Resources.settings_tab_about, BuildAboutTab()));
        root.Children.Add(_tabs);

        if (selectedTab >= 0 && selectedTab < _tabs.Items.Count)
        {
            _tabs.SelectedIndex = selectedTab;
        }
    }

    private static TabItem CreateTab(string header, UIElement content)
        => new TabItem
        {
            Header = header,
            Content = content,
            Padding = new Thickness(14, 7, 14, 7),
            FontSize = 13,
        };

    private static UIElement TabPage(params UIElement[] cards)
    {
        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };
        foreach (var card in cards)
        {
            panel.Children.Add(card);
        }

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static Border Card(params UIElement[] children)
    {
        var stack = new StackPanel();
        foreach (var child in children)
        {
            stack.Children.Add(child);
        }

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE3, 0xE3, 0xE9)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 4),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
    }

    private static TextBlock SectionHeader(string title)
        => new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x66)),
            Margin = new Thickness(0, 0, 0, 10),
        };

    /// <summary>Label + control + optional hint, with uniform spacing.</summary>
    private static UIElement Field(string? label, UIElement control, string? hint = null)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (!string.IsNullOrEmpty(label))
        {
            stack.Children.Add(Label(label));
        }

        stack.Children.Add(control);
        if (!string.IsNullOrEmpty(hint))
        {
            stack.Children.Add(Hint(hint));
        }

        return stack;
    }

    private static TextBox CreateTextBox(string? text = null, bool readOnly = false)
        => new TextBox
        {
            Text = text ?? string.Empty,
            IsReadOnly = readOnly,
            MinHeight = 30,
            Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xDA)),
        };

    private static TextBox NumberBox()
    {
        var box = CreateTextBox();
        box.Width = 110;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        return box;
    }

    private static PasswordBox CreatePasswordBox()
        => new PasswordBox
        {
            MinHeight = 30,
            Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xDA)),
        };

    private static ComboBox CreateCombo()
        => new ComboBox
        {
            MinHeight = 30,
            Padding = new Thickness(8, 4, 6, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

    private static Button PrimaryButton(string text)
        => new Button
        {
            Content = text,
            Height = 30,
            MinWidth = 88,
            Padding = new Thickness(14, 0, 14, 0),
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD)),
            BorderThickness = new Thickness(1),
            Template = RoundedButtonTemplate(),
        };

    private static Button SecondaryButton(string text)
        => new Button
        {
            Content = text,
            Height = 30,
            MinWidth = 76,
            Padding = new Thickness(12, 0, 12, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x31)),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xDA)),
            BorderThickness = new Thickness(1),
            Template = RoundedButtonTemplate(),
        };

    private static ControlTemplate RoundedButtonTemplate()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>"
            + "<Border x:Name='chrome' CornerRadius='5' Background='{TemplateBinding Background}'"
            + " BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}'"
            + " Padding='{TemplateBinding Padding}'>"
            + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
            + "</Border>"
            + "<ControlTemplate.Triggers>"
            + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='chrome' Property='Opacity' Value='0.86'/></Trigger>"
            + "<Trigger Property='IsPressed' Value='True'><Setter TargetName='chrome' Property='Opacity' Value='0.72'/></Trigger>"
            + "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='chrome' Property='Opacity' Value='0.45'/></Trigger>"
            + "</ControlTemplate.Triggers>"
            + "</ControlTemplate>";

        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static string ReadPluginVersion()
    {
        try
        {
            var dir = Path.GetDirectoryName(typeof(SnipSettingsWindow).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
            {
                return "1.4.0";
            }

            var jsonPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(jsonPath))
            {
                return "1.4.0";
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.TryGetProperty("Version", out var v))
            {
                return v.GetString() ?? "1.4.0";
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings: read plugin.json version failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
        }

        return "1.4.0";
    }

    private static TextBlock Label(string text)
        => new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x42)),
            Margin = new Thickness(0, 0, 0, 5),
        };

    private static TextBlock Hint(string text)
        => new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x78)),
            FontSize = 12,
            Margin = new Thickness(0, 5, 0, 0),
        };
}
