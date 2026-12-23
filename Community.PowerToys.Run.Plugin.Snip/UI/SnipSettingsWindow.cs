// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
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
    private const int TranslatePageIndex = 2;
    private const string GitHubUrl = "https://github.com/Jotaro2025/PowerToys-Run-Snip";

    private readonly SnipSettings _target;
    private readonly SnipSettings _draft;
    private readonly Action? _onApplied;

    private readonly Dictionary<HotkeyAction, TextBox> _hotkeyBoxes = new();
    private TextBox _saveDir = null!;
    private TextBox _fileNameTemplate = null!;
    private TextBlock _fileNamePreview = null!;
    private TextBox _jpegQuality = null!;
    private CheckBox _textBackground = null!;
    private TextBox _textBackgroundColor = null!;
    private TextBox _textBackgroundOpacity = null!;
    private CheckBox _beautify = null!;
    private TextBox _beautifyPadding = null!;
    private TextBox _beautifyRadius = null!;
    private CheckBox _beautifyShadow = null!;
    private TextBox _beautifyBackground = null!;
    private CheckBox _copyAfter = null!;
    private CheckBox _notifyOnCopy = null!;
    private CheckBox _checkForUpdates = null!;
    private CheckBox _verboseScrollLogging = null!;
    private CheckBox _autoSave = null!;
    private CheckBox _historyEnabled = null!;
    private TextBlock _historyStatus = null!;
    private TextBox _delayMs = null!;
    private TextBox _scrollIntervalMs = null!;
    private TextBox _scrollMaxTiles = null!;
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
    private ComboBox _ocrBackend = null!;
    private CheckBox _prewarmOcr = null!;
    private bool _suppressLanguageChanged;
    private FluentSettingsTheme _theme = FluentSettingsTheme.Detect();
    private int _selectedPageIndex;
    private UIElement[] _pages = [];
    private Border[] _navButtons = [];
    private Border[] _navIndicators = [];
    private TextBlock _pageTitleBlock = null!;
    private ContentControl _pageHost = null!;
    private string[] _pageTitles = [];
    private bool _draftLoadedIntoUi;
    private bool _translatePageDataLoaded;

    public SnipSettingsWindow(SnipSettings settings, Action? onApplied = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _target = settings;
        _onApplied = onApplied;
        _draft = settings.Clone();

        Width = 780;
        MinWidth = 660;
        Height = 680;
        MinHeight = 520;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Topmost = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        _theme.ApplyWindowChrome(this);

        BuildUi();
        LoadDraftIntoUi();
        UpdateTranslateVisibility();

        _apiStatusTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _apiStatusTimer.Tick += (_, _) =>
        {
            try
            {
                UpdateLocalApiStatus();
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip settings API status refresh failed: {ex.Message}", typeof(SnipSettingsWindow));
            }
        };
        _apiStatusTimer.Start();

        Closed += (_, _) =>
        {
            _apiStatusTimer?.Stop();
            if (DialogResult != true)
            {
                // Revert any live-applied draft (API settings preview) to
                // the saved target. This must run even after an earlier
                // Apply: Apply copied the then-draft into _target, but
                // edits made after it were live-applied from the draft
                // only, so skipping the revert would leave unsaved API
                // settings running. Save-and-close sets DialogResult, so
                // the saved state is never reverted. Guarded: this window
                // may outlive plugin Dispose, whose teardown already
                // stopped the API; reverting must not resurrect it.
                LocalTranslationApi.TryApplyUnlessStopped(_target);
            }
        };
    }

    /// <summary>Rebuilds chrome + pages from current resource culture (live language switch).</summary>
    private void BuildUi()
    {
        // Fresh controls: draft values and the translate page's disk-backed
        // status must be (re)loaded into them.
        _draftLoadedIntoUi = false;
        _translatePageDataLoaded = false;
        _theme = FluentSettingsTheme.Detect();
        _theme.ApplyWindowChrome(this);

        Title = Properties.Resources.settings_window_title;

        var root = new DockPanel { LastChildFill = true, Background = _theme.CanvasBg };
        Content = root;

        // Footer: hairline separator + right-aligned actions.
        var footer = new Border
        {
            Background = _theme.FooterBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 12),
        };
        DockPanel.SetDock(footer, Dock.Bottom);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var cancel = SecondaryButton(Properties.Resources.settings_cancel);
        cancel.MinWidth = 96;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) =>
        {
            DialogResult = false;
            Close();
        };

        var apply = SecondaryButton(Properties.Resources.settings_apply);
        apply.MinWidth = 88;
        apply.Margin = new Thickness(0, 0, 8, 0);
        apply.Click += (_, _) => OnSave(closeWindow: false);

        var save = PrimaryButton(Properties.Resources.settings_save);
        save.MinWidth = 96;
        save.IsDefault = true;
        save.Click += (_, _) => OnSave(closeWindow: true);

        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        buttons.Children.Add(save);

        _footerStatus = new TextBlock
        {
            Foreground = _theme.SuccessText,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var footerRow = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        footerRow.Children.Add(buttons);
        footerRow.Children.Add(_footerStatus);
        footer.Child = footerRow;
        root.Children.Add(footer);

        // Main shell: PowerToys-style Left Navigation Rail + Right Content Area.
        var shell = new Grid();
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(204) });
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _pageTitles =
        [
            Properties.Resources.settings_tab_general,
            Properties.Resources.settings_tab_hotkey,
            Properties.Resources.settings_tab_translate,
            Properties.Resources.settings_tab_about,
        ];
        _pages =
        [
            BuildGeneralTab(),
            BuildHotkeyTab(),
            BuildTranslateTab(),
            BuildAboutTab(),
        ];

        var navRail = BuildNavigationRail();
        Grid.SetColumn(navRail, 0);
        shell.Children.Add(navRail);

        var contentGrid = new Grid { Margin = new Thickness(12, 16, 16, 0) };
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _pageTitleBlock = new TextBlock
        {
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextPrimary,
            Margin = new Thickness(4, 0, 0, 14),
        };
        Grid.SetRow(_pageTitleBlock, 0);
        contentGrid.Children.Add(_pageTitleBlock);

        _pageHost = new ContentControl();
        Grid.SetRow(_pageHost, 1);
        contentGrid.Children.Add(_pageHost);

        Grid.SetColumn(contentGrid, 1);
        shell.Children.Add(contentGrid);
        root.Children.Add(shell);

        SelectPage(_selectedPageIndex);
    }

    private Border BuildNavigationRail()
    {
        var rail = new StackPanel { Margin = new Thickness(12, 16, 8, 12) };

        // Top plugin header badge (matches PowerToys Settings left rail header).
        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 2, 8, 18),
        };
        var iconImage = LoadHeaderIcon();
        if (iconImage != null)
        {
            iconImage.Width = 24;
            iconImage.Height = 24;
            iconImage.Margin = new Thickness(0, 0, 10, 0);
            iconImage.VerticalAlignment = VerticalAlignment.Center;
            headerRow.Children.Add(iconImage);
        }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = Properties.Resources.plugin_name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextPrimary,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"v{ReadPluginVersion()}",
            FontSize = 11,
            Foreground = _theme.TextSecondary,
        });
        headerRow.Children.Add(titleStack);
        rail.Children.Add(headerRow);

        string[] glyphs = ["\uE713", "\uE765", "\uE8C1", "\uE946"];
        _navButtons = new Border[_pageTitles.Length];
        _navIndicators = new Border[_pageTitles.Length];

        for (int i = 0; i < _pageTitles.Length; i++)
        {
            int index = i;
            var indicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = _theme.Accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 10, 0),
                Visibility = Visibility.Hidden,
            };

            var icon = new TextBlock
            {
                Text = glyphs[i],
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = _theme.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };

            var label = new TextBlock
            {
                Text = _pageTitles[i],
                FontSize = 13.5,
                Foreground = _theme.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(indicator);
            row.Children.Add(icon);
            row.Children.Add(label);

            var item = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 3),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = row,
            };
            item.MouseEnter += (_, _) =>
            {
                if (_selectedPageIndex != index)
                {
                    item.Background = _theme.NavItemHover;
                }
            };
            item.MouseLeave += (_, _) =>
            {
                item.Background = _selectedPageIndex == index ? _theme.NavItemActive : Brushes.Transparent;
            };
            item.MouseLeftButtonUp += (_, _) => SelectPage(index);

            _navButtons[i] = item;
            _navIndicators[i] = indicator;
            rail.Children.Add(item);
        }

        return new Border
        {
            Background = _theme.NavPaneBg,
            Child = rail,
        };
    }

    private void SelectPage(int index)
    {
        if (_pages.Length == 0)
        {
            return;
        }

        if (index < 0 || index >= _pages.Length)
        {
            index = 0;
        }

        _selectedPageIndex = index;
        _pageTitleBlock.Text = _pageTitles[index];
        _pageHost.Content = _pages[index];

        for (int i = 0; i < _navButtons.Length; i++)
        {
            bool active = i == index;
            _navButtons[i].Background = active ? _theme.NavItemActive : Brushes.Transparent;
            _navIndicators[i].Visibility = active ? Visibility.Visible : Visibility.Hidden;
        }

        if (index == TranslatePageIndex)
        {
            EnsureTranslatePageData();
        }
    }

    /// <summary>
    /// Loads the translate page's disk-backed status (installed model packs
    /// with sizes, translation-cache entry count) on first visit instead of
    /// synchronously at window construction: opening settings to change a
    /// hotkey should not enumerate the model directory or deserialize the
    /// whole translation cache. No-op until the draft is in the controls,
    /// because the pack list is read from the model-dir text box.
    /// </summary>
    private void EnsureTranslatePageData()
    {
        if (_translatePageDataLoaded || !_draftLoadedIntoUi)
        {
            return;
        }

        _translatePageDataLoaded = true;
        UpdateTranslationCacheStatus(cleared: false);
        RefreshInstalledFirefoxNmtPacks();
    }

    private Image? LoadHeaderIcon()
    {
        try
        {
            var dir = Path.GetDirectoryName(typeof(SnipSettingsWindow).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }

            var file = _theme.IsDark ? "Snip.dark.png" : "Snip.light.png";
            var path = Path.Combine(dir, "Images", file);
            if (!File.Exists(path))
            {
                return null;
            }

            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return new Image { Source = bmp };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static UIElement TabPage(params UIElement[] cards)
    {
        var panel = new StackPanel { Margin = new Thickness(2, 0, 8, 16) };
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

    private Border SettingsCard(params UIElement[] children) => _theme.CreateSettingsCard(children);

    private UIElement SettingsRow(string? glyph, string title, UIElement control, string? description = null)
        => _theme.CreateSettingsRow(glyph, title, control, description);

    private TextBlock SectionHeader(string title) => _theme.CreateSectionTitle(title);

    /// <summary>Label + control + optional hint, with uniform spacing.</summary>
    private UIElement Field(string? label, UIElement control, string? hint = null)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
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

    private TextBox CreateTextBox(string? text = null, bool readOnly = false)
        => _theme.CreateTextBox(text, readOnly);

    private TextBox NumberBox()
    {
        var box = CreateTextBox();
        box.Width = 104;
        box.HorizontalAlignment = HorizontalAlignment.Right;
        return box;
    }

    private ComboBox CreateCombo() => _theme.CreateComboBox();

    private CheckBox CreateToggle(string? accessibleName = null) => _theme.CreateToggleSwitch(accessibleName);

    private Button PrimaryButton(string text) => _theme.CreatePrimaryButton(text);

    private Button SecondaryButton(string text) => _theme.CreateSecondaryButton(text);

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

    private TextBlock Label(string text) => _theme.CreateFieldLabel(text);

    private TextBlock Hint(string text) => _theme.CreateHint(text);
}
