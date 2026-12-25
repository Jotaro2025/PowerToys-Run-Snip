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
/// Dedicated Snip settings window (General / Save &amp; Export / Annotate &amp; Beautify /
/// Hotkey / OCR &amp; Translate / About). Code-built WPF to match other plugin dialogs.
/// </summary>
public sealed partial class SnipSettingsWindow : Window
{
    private const int TranslatePageIndex = 4;
    private const string GitHubUrl = "https://github.com/Jotaro2025/PowerToys-Run-Snip";

    // Latest applied snapshot (initially the one the window opened with).
    // Never mutated: Apply/Save replaces it with a fresh instance and
    // reports that instance through _onApplied, matching Main's immutable
    // snapshot publication.
    private readonly SnipSettings _draft;
    private readonly Action<SnipSettings>? _onApplied;
    private readonly Func<SnipSettings>? _currentSettings;

    private readonly Dictionary<HotkeyAction, TextBox> _hotkeyBoxes = new();
    private SnipSettings _target;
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
    private TextBox _beautifyShadowIntensity = null!;
    private ComboBox _beautifyBackgroundPreset = null!;
    private TextBox _beautifyBackground = null!;
    private Border _beautifyPreviewOuter = null!;
    private Border _beautifyPreviewInner = null!;
    private System.Windows.Media.Effects.DropShadowEffect _beautifyPreviewShadow = null!;
    private CheckBox _copyAfter = null!;
    private CheckBox _notifyOnCopy = null!;
    private CheckBox _checkForUpdates = null!;
    private CheckBox _verboseScrollLogging = null!;
    private CheckBox _autoSave = null!;
    private CheckBox _historyEnabled = null!;
    private TextBox _historyRetentionDays = null!;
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
    private PasswordBox _localApiTokenMasked = null!;
    private Button _localApiTokenToggle = null!;
    private bool _tokenVisible;
    private ComboBox _defaultSaveFormat = null!;
    private CheckBox _openFolderAfterSave = null!;
    private TextBox _gifIntervalMs = null!;
    private TextBox _gifMaxDimension = null!;
    private TextBox _gifMaxFrames = null!;
    private TextBox _searchBox = null!;
    private string _settingsSearchNeedle = string.Empty;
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
    private System.Threading.CancellationTokenSource? _modelDownloadCts;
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
    private TextBlock[] _navLabels = [];
    private TextBlock[] _navIcons = [];
    private TextBlock _pageTitleBlock = null!;
    private ContentControl _pageHost = null!;
    private string[] _pageTitles = [];
    private bool _draftLoadedIntoUi;
    private bool _translatePageDataLoaded;

    public SnipSettingsWindow(
        SnipSettings settings,
        Action<SnipSettings>? onApplied = null,
        Func<SnipSettings>? currentSettings = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _target = settings;
        _onApplied = onApplied;
        _currentSettings = currentSettings;
        _draft = settings.Clone();

        Width = 840;
        MinWidth = 700;
        Height = 700;
        MinHeight = 540;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Topmost = true;
        FontFamily = FluentSettingsTheme.BodyFont;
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

        Deactivated += (_, _) =>
        {
            // A revealed token must not stay on screen behind other
            // windows / in a later screenshot of the desktop.
            if (_tokenVisible && _localApiToken != null)
            {
                SetTokenVisible(false);
            }
        };
        Closed += (_, _) =>
        {
            _apiStatusTimer?.Stop();
            _modelDownloadCts?.Cancel();
            if (_localApiToken != null)
            {
                _localApiToken.Text = string.Empty;
            }

            if (_localApiTokenMasked != null)
            {
                _localApiTokenMasked.Password = string.Empty;
            }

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
                LocalTranslationApi.TryApplyUnlessStopped(_currentSettings?.Invoke() ?? _target);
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

        // Fresh controls include an empty search box; a needle from the
        // previous build must not keep filtering the new pages.
        _settingsSearchNeedle = string.Empty;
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

        var reset = SecondaryButton(Properties.Resources.settings_reset_defaults);
        reset.MinWidth = 96;
        reset.Click += (_, _) => OnResetDefaults();
        DockPanel.SetDock(reset, Dock.Left);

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
        footerRow.Children.Add(reset);
        footerRow.Children.Add(buttons);
        _footerStatus.Margin = new Thickness(12, 0, 0, 0);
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
            Properties.Resources.settings_tab_export,
            Properties.Resources.settings_tab_annotation,
            Properties.Resources.settings_tab_hotkey,
            Properties.Resources.settings_tab_ocr_translate,
            Properties.Resources.settings_tab_about,
        ];
        _pages =
        [
            BuildGeneralTab(),
            BuildExportTab(),
            BuildAnnotationTab(),
            BuildHotkeyTab(),
            BuildTranslateTab(),
            BuildAboutTab(),
        ];

        var navRail = BuildNavigationRail();
        Grid.SetColumn(navRail, 0);
        shell.Children.Add(navRail);

        var contentGrid = new Grid { Margin = new Thickness(12, 16, 16, 0) };
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _searchBox = CreateTextBox();
        _searchBox.Margin = new Thickness(4, 0, 0, 10);
        System.Windows.Automation.AutomationProperties.SetName(
            _searchBox, Properties.Resources.settings_search_placeholder);
        _searchBox.ToolTip = Properties.Resources.settings_search_placeholder;
        var searchPlaceholder = new TextBlock
        {
            Text = Properties.Resources.settings_search_placeholder,
            Foreground = _theme.TextTertiary,
            Margin = new Thickness(14, 0, 0, 10),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _searchBox.TextChanged += (_, _) =>
        {
            searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
            ApplySettingsSearch(_searchBox.Text);
        };
        var searchHost = new Grid();
        searchHost.Children.Add(_searchBox);
        searchHost.Children.Add(searchPlaceholder);
        Grid.SetRow(searchHost, 1);
        contentGrid.Children.Add(searchHost);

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
        Grid.SetRow(_pageHost, 2);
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

        string[] glyphs = ["\uE713", "\uE74E", "\uE70F", "\uE765", "\uE8C1", "\uE946"];
        _navButtons = new Border[_pageTitles.Length];
        _navIndicators = new Border[_pageTitles.Length];
        _navLabels = new TextBlock[_pageTitles.Length];
        _navIcons = new TextBlock[_pageTitles.Length];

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

                // Keyboard reachable: Tab lands here, Enter/Space selects,
                // Up/Down move between pages like a list.
                Focusable = true,
            };
            System.Windows.Automation.AutomationProperties.SetName(item, _pageTitles[i]);
            item.KeyDown += (_, e) =>
            {
                switch (e.Key)
                {
                    case Key.Enter:
                    case Key.Space:
                        SelectPage(index);
                        e.Handled = true;
                        break;
                    case Key.Down:
                        SelectPage(Math.Min(index + 1, _pageTitles.Length - 1));
                        _navButtons[_selectedPageIndex].Focus();
                        e.Handled = true;
                        break;
                    case Key.Up:
                        SelectPage(Math.Max(index - 1, 0));
                        _navButtons[_selectedPageIndex].Focus();
                        e.Handled = true;
                        break;
                }
            };

            // Hover/focus backgrounds pair with HoverText in high
            // contrast (ControlBrush + ControlText); the active row
            // pairs NavItemActive with AccentText. Icon and label both
            // follow, or the glyph stays WindowText on Highlight.
            void SetNavForeground(Brush brush)
            {
                label.Foreground = brush;
                icon.Foreground = brush;
            }

            item.GotKeyboardFocus += (_, _) =>
            {
                if (_selectedPageIndex != index)
                {
                    item.Background = _theme.NavItemHover;
                    SetNavForeground(_theme.HoverText);
                }
            };
            item.LostKeyboardFocus += (_, _) =>
            {
                item.Background = _selectedPageIndex == index ? _theme.NavItemActive : Brushes.Transparent;
                SetNavForeground(_selectedPageIndex == index && _theme.IsHighContrast
                    ? _theme.AccentText
                    : _theme.TextPrimary);
            };
            item.MouseEnter += (_, _) =>
            {
                if (_selectedPageIndex != index)
                {
                    item.Background = _theme.NavItemHover;
                    SetNavForeground(_theme.HoverText);
                }
            };
            item.MouseLeave += (_, _) =>
            {
                item.Background = _selectedPageIndex == index ? _theme.NavItemActive : Brushes.Transparent;
                SetNavForeground(_selectedPageIndex == index && _theme.IsHighContrast
                    ? _theme.AccentText
                    : _theme.TextPrimary);
            };
            item.MouseLeftButtonUp += (_, _) => SelectPage(index);

            _navButtons[i] = item;
            _navIndicators[i] = indicator;
            _navLabels[i] = label;
            _navIcons[i] = icon;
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
            if (_theme.IsHighContrast && i < _navLabels.Length)
            {
                // Selected row sits on the Highlight brush in high
                // contrast; label and icon must use HighlightText, not
                // WindowText.
                var brush = active ? _theme.AccentText : _theme.TextPrimary;
                _navLabels[i].Foreground = brush;
                if (i < _navIcons.Length)
                {
                    _navIcons[i].Foreground = brush;
                }
            }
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

    internal int PageCount => _pages.Length;

    internal string FileNameTemplateText => _fileNameTemplate?.Text ?? string.Empty;

    internal void SetFileNameTemplateForTest(string text, int selectionStart, int selectionLength)
    {
        if (_fileNameTemplate == null)
        {
            return;
        }

        _fileNameTemplate.Text = text;
        _fileNameTemplate.Select(selectionStart, selectionLength);
    }

    internal void ApplySettingsSearchForTest(string needle) => ApplySettingsSearch(needle);

    internal Visibility HotkeyStatusVisibility => _hotkeyStatus?.Visibility ?? Visibility.Collapsed;

    internal void InsertTemplatePlaceholder(string token)
    {
        if (_fileNameTemplate == null || string.IsNullOrEmpty(token))
        {
            return;
        }

        string current = _fileNameTemplate.Text ?? string.Empty;

        // Replace the selection, not the text after the caret: with a
        // left-to-right selection CaretIndex sits at the selection END,
        // so deleting from the caret ate the following characters (and
        // Ctrl+A + chip appended instead of replacing).
        int start = Math.Clamp(_fileNameTemplate.SelectionStart, 0, current.Length);
        int selLen = Math.Clamp(_fileNameTemplate.SelectionLength, 0, current.Length - start);
        string updated = current.Remove(start, selLen).Insert(start, token);
        _fileNameTemplate.Text = updated;
        _fileNameTemplate.CaretIndex = start + token.Length;
        _fileNameTemplate.Focus();
    }

    private UIElement IconField(string glyph, string title, UIElement control, string? description = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16,
            Foreground = _theme.TextPrimary,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var body = new StackPanel();
        var titleBlock = Label(title);
        body.Children.Add(titleBlock);
        if (!string.IsNullOrEmpty(description))
        {
            var desc = Hint(description);
            desc.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(desc);
        }

        System.Windows.Automation.AutomationProperties.SetLabeledBy(control, titleBlock);
        if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(control)))
        {
            System.Windows.Automation.AutomationProperties.SetName(control, title);
        }

        if (FindFirstEditor(control) is { } editor && !ReferenceEquals(editor, control))
        {
            System.Windows.Automation.AutomationProperties.SetLabeledBy(editor, titleBlock);
            if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(editor)))
            {
                System.Windows.Automation.AutomationProperties.SetName(editor, title);
            }
        }

        body.Children.Add(control);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        return grid;
    }

    private Border SettingsCard(params UIElement[] children) => _theme.CreateSettingsCard(children);

    private UIElement SettingsRow(string? glyph, string title, UIElement control, string? description = null)
        => _theme.CreateSettingsRow(glyph, title, control, description);

    // Tag marks real section headers for FilterPage: status/hint
    // TextBlocks that are direct page children must not be treated as
    // section headers (search used to collapse them permanently).
    private TextBlock SectionHeader(string title)
    {
        var header = _theme.CreateSectionTitle(title);
        header.Tag = SectionHeaderTag;
        return header;
    }

    private const string SectionHeaderTag = "settings-section-header";

    /// <summary>Label + control + optional hint, with uniform spacing.</summary>
    private UIElement Field(string? label, UIElement control, string? hint = null)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        if (!string.IsNullOrEmpty(label))
        {
            var labelBlock = Label(label);
            stack.Children.Add(labelBlock);
            System.Windows.Automation.AutomationProperties.SetLabeledBy(control, labelBlock);
            if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(control)))
            {
                System.Windows.Automation.AutomationProperties.SetName(control, label);
            }

            // Rows wrap the real editor in a DockPanel (browse/copy
            // buttons); label the editor itself too.
            if (FindFirstEditor(control) is { } editor && !ReferenceEquals(editor, control))
            {
                System.Windows.Automation.AutomationProperties.SetLabeledBy(editor, labelBlock);
                if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(editor)))
                {
                    System.Windows.Automation.AutomationProperties.SetName(editor, label);
                }
            }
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

    // plugin.json is the version source; the assembly version is injected
    // from it at build time, so it is the correct fallback (never a
    // hard-coded literal that drifts behind releases).
    private static string AssemblyVersionFallback()
        => typeof(SnipSettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static string ReadPluginVersion()
    {
        try
        {
            var dir = Path.GetDirectoryName(typeof(SnipSettingsWindow).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
            {
                return AssemblyVersionFallback();
            }

            var jsonPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(jsonPath))
            {
                return AssemblyVersionFallback();
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.TryGetProperty("Version", out var v))
            {
                return v.GetString() ?? AssemblyVersionFallback();
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings: read plugin.json version failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
        }

        return AssemblyVersionFallback();
    }

    private static UIElement? FindFirstEditor(UIElement root)
    {
        if (root is TextBox or ComboBox or PasswordBox)
        {
            return root;
        }

        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (FindFirstEditor(child) is { } found)
                {
                    return found;
                }
            }
        }
        else if (root is Border border && border.Child != null)
        {
            return FindFirstEditor(border.Child);
        }
        else if (root is ContentControl content && content.Content is UIElement inner)
        {
            return FindFirstEditor(inner);
        }

        return null;
    }

    /// <summary>
    /// Token text whichever of the masked/plain editors is showing. Only
    /// the showing editor ever holds the value: the collapsed plain
    /// TextBox must not keep the token readable through UI Automation
    /// while masked, and vice versa. Setting a non-empty value is an
    /// explicit user replacement, so it clears the undecryptable-stored-
    /// token guard.
    /// </summary>
    private string TokenText
    {
        get => _tokenVisible ? (_localApiToken.Text ?? string.Empty) : (_localApiTokenMasked.Password ?? string.Empty);
        set
        {
            string text = value ?? string.Empty;
            _localApiToken.Text = _tokenVisible ? text : string.Empty;
            _localApiTokenMasked.Password = _tokenVisible ? string.Empty : text;
            if (!string.IsNullOrEmpty(text))
            {
                _draft.LocalApiTokenUndecryptable = false;
            }
        }
    }

    private void SetTokenVisible(bool visible)
    {
        string current = TokenText;
        _tokenVisible = visible;
        _localApiToken.Text = visible ? current : string.Empty;
        _localApiTokenMasked.Password = visible ? string.Empty : current;
        _localApiToken.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _localApiTokenMasked.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (_localApiTokenToggle != null)
        {
            _localApiTokenToggle.Content = visible
                ? Properties.Resources.settings_local_api_hide_token
                : Properties.Resources.settings_local_api_show_token;
        }
    }

    /// <summary>
    /// Filters setting cards across every page by their visible text
    /// (titles, descriptions, labels, automation names — never editor
    /// values such as the token). Empty query restores everything; when
    /// the current page has no match, jumps to the first page that does.
    /// </summary>
    private void ApplySettingsSearch(string? query)
    {
        string needle = (query ?? string.Empty).Trim();
        _settingsSearchNeedle = needle;
        int firstPageWithMatch = -1;
        int currentPageMatches = 0;
        for (int page = 0; page < _pages.Length; page++)
        {
            int matches = FilterPage(_pages[page], needle);
            if (matches > 0 && firstPageWithMatch < 0)
            {
                firstPageWithMatch = page;
            }

            if (page == _selectedPageIndex)
            {
                currentPageMatches = matches;
            }
        }

        if (needle.Length == 0)
        {
            if (_footerStatus != null)
            {
                _footerStatus.Text = string.Empty;
            }

            // Clearing the search un-hides every row, including the
            // Firefox NMT panel: re-apply the provider gate so it does
            // not stay visible while the provider is Off.
            UpdateTranslateVisibility();
            return;
        }

        if (currentPageMatches == 0 && firstPageWithMatch >= 0)
        {
            SelectPage(firstPageWithMatch);
        }

        if (_footerStatus != null)
        {
            _footerStatus.Text = firstPageWithMatch < 0
                ? Properties.Resources.settings_search_no_results.Replace("{0}", needle, StringComparison.Ordinal)
                : string.Empty;
        }

        // The Firefox NMT panel's visibility also depends on the selected
        // provider; filtering must not resurrect it while provider is Off.
        UpdateTranslateVisibility();
    }

    private static int FilterPage(UIElement page, string needle)
    {
        if (page is not ScrollViewer viewer || viewer.Content is not StackPanel panel)
        {
            return 0;
        }

        int matches = 0;
        TextBlock? pendingSection = null;
        bool sectionHasVisibleCard = false;
        foreach (UIElement child in panel.Children)
        {
            if (child is TextBlock section && section.Tag as string == SectionHeaderTag)
            {
                if (pendingSection != null)
                {
                    pendingSection.Visibility = sectionHasVisibleCard ? Visibility.Visible : Visibility.Collapsed;
                }

                pendingSection = section;
                sectionHasVisibleCard = false;
                continue;
            }

            bool visible = needle.Length == 0
                || CollectSearchText(child).Contains(needle, StringComparison.OrdinalIgnoreCase);
            child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (child is Border card && card.Child is StackPanel cardStack && cardStack.Children.Count > 1)
            {
                // Multi-row cards (hotkeys, translate sub-panels): narrow
                // to the matching rows so one hit does not show the card.
                foreach (UIElement row in cardStack.Children)
                {
                    bool rowVisible = needle.Length == 0
                        || CollectSearchText(row).Contains(needle, StringComparison.OrdinalIgnoreCase);
                    row.Visibility = rowVisible ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            if (visible)
            {
                matches++;
                sectionHasVisibleCard = true;
            }
        }

        if (pendingSection != null)
        {
            pendingSection.Visibility = sectionHasVisibleCard ? Visibility.Visible : Visibility.Collapsed;
        }

        return matches;
    }

    private static string CollectSearchText(UIElement root)
    {
        var parts = new List<string>();
        CollectSearchText(root, parts);
        return string.Join("\n", parts);
    }

    private static void CollectSearchText(UIElement element, List<string> parts)
    {
        if (element is TextBlock block && !string.IsNullOrEmpty(block.Text))
        {
            parts.Add(block.Text);
        }

        string? name = System.Windows.Automation.AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(name))
        {
            parts.Add(name);
        }

        switch (element)
        {
            case Panel panel:
                foreach (UIElement child in panel.Children)
                {
                    CollectSearchText(child, parts);
                }

                break;
            case Border border when border.Child != null:
                CollectSearchText(border.Child, parts);
                break;
            case ContentControl content when content.Content is UIElement inner:
                CollectSearchText(inner, parts);
                break;
            case ComboBox combo:
                foreach (var item in combo.Items)
                {
                    if (item is ComboBoxItem comboItem && comboItem.Content is string text)
                    {
                        parts.Add(text);
                    }
                }

                break;
        }
    }

    private TextBlock Label(string text) => _theme.CreateFieldLabel(text);

    private TextBlock Hint(string text) => _theme.CreateHint(text);
}
