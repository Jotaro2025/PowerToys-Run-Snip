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

public sealed partial class SnipSettingsWindow
{
    private UIElement BuildGeneralTab()
    {
        _uiLanguage = CreateCombo();
        _uiLanguage.Items.Add(new ComboBoxItem
        {
            Content = "跟随系统 / Follow system",
            Tag = UiLanguageHelper.System,
        });
        _uiLanguage.Items.Add(new ComboBoxItem
        {
            Content = "English",
            Tag = UiLanguageHelper.English,
        });
        _uiLanguage.Items.Add(new ComboBoxItem
        {
            Content = "简体中文",
            Tag = UiLanguageHelper.ChineseSimplified,
        });
        _uiLanguage.SelectionChanged += OnUiLanguageSelectionChanged;

        _copyAfter = CreateToggle(Properties.Resources.opt_copy_label);
        _notifyOnCopy = CreateToggle(Properties.Resources.opt_notify_copy_label);
        _autoSave = CreateToggle(Properties.Resources.opt_autosave_label);
        _delayMs = NumberBox();
        _checkForUpdates = CreateToggle(Properties.Resources.opt_check_updates_label);
        _verboseScrollLogging = CreateToggle(Properties.Resources.opt_verbose_scroll_label);

        return TabPage(
            SectionHeader(Properties.Resources.settings_section_interface),
            SettingsCard(
                SettingsRow("\uE774", Properties.Resources.opt_ui_lang_label, _uiLanguage, Properties.Resources.opt_ui_lang_desc)),
            SectionHeader(Properties.Resources.settings_section_capture),
            SettingsCard(
                SettingsRow("\uE8C8", Properties.Resources.opt_copy_label, _copyAfter)),
            SettingsCard(
                SettingsRow("\uE7E7", Properties.Resources.opt_notify_copy_label, _notifyOnCopy, Properties.Resources.opt_notify_copy_desc)),
            SettingsCard(
                SettingsRow("\uE74E", Properties.Resources.opt_autosave_label, _autoSave)),
            SettingsCard(
                SettingsRow("\uE823", Properties.Resources.opt_delay_label, _delayMs, Properties.Resources.opt_delay_desc)),
            SectionHeader(Properties.Resources.settings_section_about),
            SettingsCard(
                SettingsRow("\uE895", Properties.Resources.opt_check_updates_label, _checkForUpdates, Properties.Resources.opt_check_updates_desc)),
            SettingsCard(
                SettingsRow("\uE9D9", Properties.Resources.opt_verbose_scroll_label, _verboseScrollLogging, Properties.Resources.opt_verbose_scroll_desc)));
    }

    private UIElement BuildExportTab()
    {
        _saveDir = CreateTextBox();
        _fileNameTemplate = CreateTextBox();
        _fileNameTemplate.TextChanged += (_, _) => UpdateFileNamePreview();
        _fileNamePreview = new TextBlock
        {
            Foreground = _theme.TextSecondary,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var previewPill = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(30, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _fileNamePreview,
        };

        var templateChips = BuildTemplatePlaceholderChips();
        var templateControl = new StackPanel();
        templateControl.Children.Add(_fileNameTemplate);
        templateControl.Children.Add(templateChips);

        _jpegQuality = NumberBox();
        _defaultSaveFormat = CreateCombo();
        foreach (var format in Enum.GetValues<ImageFileFormat>())
        {
            _defaultSaveFormat.Items.Add(new ComboBoxItem
            {
                Content = format == ImageFileFormat.Jpeg ? "JPEG" : format.ToString().ToUpperInvariant(),
                Tag = format,
            });
        }

        _defaultSaveFormat.SelectionChanged += (_, _) => UpdateFileNamePreview();
        _openFolderAfterSave = CreateToggle(Properties.Resources.opt_open_folder_after_save_label);

        _gifIntervalMs = NumberBox();
        _gifMaxDimension = NumberBox();
        _gifMaxFrames = NumberBox();
        _scrollIntervalMs = NumberBox();
        _scrollMaxTiles = NumberBox();

        return TabPage(
            SectionHeader(Properties.Resources.settings_section_export),
            SettingsCard(
                IconField("\uE8B7", Properties.Resources.opt_save_dir_label, BuildSaveDirectoryRow(), Properties.Resources.opt_save_dir_desc)),
            SettingsCard(
                IconField("\uE8A5", Properties.Resources.opt_filename_template_label, templateControl, Properties.Resources.opt_filename_template_desc),
                previewPill),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_default_save_format_label, _defaultSaveFormat, Properties.Resources.opt_default_save_format_desc)),
            SettingsCard(
                SettingsRow("\uE8B7", Properties.Resources.opt_open_folder_after_save_label, _openFolderAfterSave, Properties.Resources.opt_open_folder_after_save_desc)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_jpeg_quality_label, _jpegQuality, Properties.Resources.opt_jpeg_quality_desc)),
            SectionHeader(Properties.Resources.settings_section_gif),
            SettingsCard(
                SettingsRow("\uE916", Properties.Resources.opt_gif_interval_label, _gifIntervalMs, Properties.Resources.opt_gif_interval_desc)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_gif_max_dimension_label, _gifMaxDimension, Properties.Resources.opt_gif_max_dimension_desc)),
            SettingsCard(
                SettingsRow("\uE74C", Properties.Resources.opt_gif_max_frames_label, _gifMaxFrames, Properties.Resources.opt_gif_max_frames_desc)),
            SectionHeader(Properties.Resources.settings_section_scroll),
            SettingsCard(
                SettingsRow("\uE916", Properties.Resources.opt_scroll_interval_label, _scrollIntervalMs, Properties.Resources.opt_scroll_interval_desc)),
            SettingsCard(
                SettingsRow("\uE74C", Properties.Resources.opt_scroll_maxtiles_label, _scrollMaxTiles, Properties.Resources.opt_scroll_maxtiles_desc)));
    }

    private WrapPanel BuildTemplatePlaceholderChips()
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        string[] tokens = ["{date}", "{time}", "{datetime}", "{ms}", "{width}", "{height}", "{seq}"];
        foreach (string token in tokens)
        {
            var chip = SecondaryButton(token);
            chip.FontSize = 11.5;
            chip.Padding = new Thickness(8, 3, 8, 3);
            chip.MinHeight = 24;
            chip.Margin = new Thickness(0, 0, 6, 4);
            chip.Click += (_, _) => InsertTemplatePlaceholder(token);
            wrap.Children.Add(chip);
        }

        return wrap;
    }

    private UIElement BuildAnnotationTab()
    {
        _beautify = CreateToggle(Properties.Resources.opt_beautify_label);
        _beautifyPadding = NumberBox();
        _beautifyPadding.TextChanged += (_, _) => UpdateBeautifyPreview();
        _beautifyRadius = NumberBox();
        _beautifyRadius.TextChanged += (_, _) => UpdateBeautifyPreview();
        _beautifyShadow = CreateToggle(Properties.Resources.opt_beautify_shadow_label);
        _beautifyShadow.Checked += (_, _) => UpdateBeautifyPreview();
        _beautifyShadow.Unchecked += (_, _) => UpdateBeautifyPreview();
        _beautifyShadowIntensity = NumberBox();
        _beautifyShadowIntensity.TextChanged += (_, _) => UpdateBeautifyPreview();
        _beautifyBackgroundPreset = CreateCombo();
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_solid, Tag = BeautifyBackgroundPreset.Solid });
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_ocean, Tag = BeautifyBackgroundPreset.Ocean });
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_sunset, Tag = BeautifyBackgroundPreset.Sunset });
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_aurora, Tag = BeautifyBackgroundPreset.Aurora });
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_lavender, Tag = BeautifyBackgroundPreset.Lavender });
        _beautifyBackgroundPreset.Items.Add(new ComboBoxItem { Content = Properties.Resources.beautify_preset_graphite, Tag = BeautifyBackgroundPreset.Graphite });
        _beautifyBackgroundPreset.SelectionChanged += (_, _) => UpdateBeautifyPreview();
        _beautifyBackground = CreateTextBox();
        _beautifyBackground.Width = 120;
        _beautifyBackground.HorizontalAlignment = HorizontalAlignment.Right;
        _beautifyBackground.TextChanged += (_, _) => UpdateBeautifyPreview();

        _beautifyPreviewShadow = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 4,
            BlurRadius = 12,
            Opacity = 0.35,
        };
        _beautifyPreviewInner = new Border
        {
            Width = 148,
            Height = 76,
            CornerRadius = new CornerRadius(8),
            Background = _theme.CardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            Effect = _beautifyPreviewShadow,
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new Border { Width = 96, Height = 8, CornerRadius = new CornerRadius(4), Background = _theme.Accent, Margin = new Thickness(0, 0, 0, 6) },
                    new Border { Width = 72, Height = 6, CornerRadius = new CornerRadius(3), Background = _theme.TextTertiary, HorizontalAlignment = HorizontalAlignment.Left },
                    new Border { Width = 104, Height = 6, CornerRadius = new CornerRadius(3), Background = _theme.CardBorder, Margin = new Thickness(0, 5, 0, 0) },
                },
            },
        };
        _beautifyPreviewOuter = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _beautifyPreviewInner,
        };
        var beautifyPreviewHost = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            MinHeight = 132,
            Margin = new Thickness(0, 8, 0, 0),
            Child = _beautifyPreviewOuter,
        };

        _textBackground = CreateToggle(Properties.Resources.opt_text_bg_label);
        _textBackgroundColor = CreateTextBox();
        _textBackgroundColor.Width = 120;
        _textBackgroundColor.HorizontalAlignment = HorizontalAlignment.Right;
        _textBackgroundOpacity = NumberBox();

        _historyEnabled = CreateToggle(Properties.Resources.opt_history_label);
        _historyRetentionDays = NumberBox();
        _historyStatus = Hint(string.Empty);

        return TabPage(
            SectionHeader(Properties.Resources.settings_section_beautify),
            SettingsCard(
                SettingsRow("\uE790", Properties.Resources.opt_beautify_label, _beautify, Properties.Resources.opt_beautify_desc),
                beautifyPreviewHost),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_beautify_preset_label, _beautifyBackgroundPreset, Properties.Resources.opt_beautify_preset_desc)),
            SettingsCard(
                SettingsRow("\uE790", Properties.Resources.opt_beautify_bg_label, _beautifyBackground)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_beautify_padding_label, _beautifyPadding)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_beautify_radius_label, _beautifyRadius)),
            SettingsCard(
                SettingsRow("\uE790", Properties.Resources.opt_beautify_shadow_label, _beautifyShadow)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_beautify_shadow_intensity_label, _beautifyShadowIntensity, Properties.Resources.opt_beautify_shadow_intensity_desc)),
            SectionHeader(Properties.Resources.settings_section_annotation),
            SettingsCard(
                SettingsRow("\uE8D2", Properties.Resources.opt_text_bg_label, _textBackground, Properties.Resources.opt_text_bg_desc)),
            SettingsCard(
                SettingsRow("\uE790", Properties.Resources.opt_text_bg_color_label, _textBackgroundColor)),
            SettingsCard(
                SettingsRow("\uE91B", Properties.Resources.opt_text_bg_opacity_label, _textBackgroundOpacity)),
            SectionHeader(Properties.Resources.settings_section_history),
            SettingsCard(
                SettingsRow("\uE81C", Properties.Resources.opt_history_label, _historyEnabled, Properties.Resources.opt_history_desc),
                new StackPanel { Margin = new Thickness(30, 8, 0, 0), Children = { BuildHistoryRow(), _historyStatus } }),
            SettingsCard(
                SettingsRow("\uE823", Properties.Resources.opt_history_retention_label, _historyRetentionDays, Properties.Resources.opt_history_retention_desc)));
    }

    private UIElement BuildSaveDirectoryRow()
    {
        var browse = SecondaryButton(Properties.Resources.settings_browse);
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        browse.Click += (_, _) => BrowseSaveDirectory();
        var row = new DockPanel();
        row.Children.Add(browse);
        row.Children.Add(_saveDir);
        return row;
    }

    private UIElement BuildHotkeyTab()
    {
        _hotkeyBoxes.Clear();
        var items = new List<UIElement>
        {
            SectionHeader(Properties.Resources.settings_section_hotkey),
            SettingsCard(Hint(Properties.Resources.settings_hotkey_hint)),
        };

        foreach (var action in HotkeyBindings.All)
        {
            var box = CreateTextBox(readOnly: true);
            box.Width = 176;
            box.Tag = action;
            box.PreviewKeyDown += OnHotkeyPreviewKeyDown;
            System.Windows.Automation.AutomationProperties.SetName(box, HotkeyBindings.Label(action));
            _hotkeyBoxes[action] = box;

            var clear = SecondaryButton(Properties.Resources.settings_hotkey_clear);
            clear.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(clear, Dock.Right);
            clear.Click += (_, _) =>
            {
                box.Text = string.Empty;
                UpdateHotkeyStatus();
            };

            var row = new DockPanel { HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(clear);
            row.Children.Add(box);
            string glyph = action switch
            {
                HotkeyAction.Region => "\uF407",
                HotkeyAction.FullScreen => "\uE740",
                HotkeyAction.ActiveWindow => "\uE737",
                HotkeyAction.History => "\uE81C",
                HotkeyAction.ClipboardEdit => "\uE77F",
                HotkeyAction.RepeatLastSelection => "\uE72C",
                _ => "\uE765",
            };
            items.Add(SettingsCard(SettingsRow(glyph, HotkeyBindings.Label(action), row)));
        }

        _hotkeyStatus = new TextBlock
        {
            Foreground = _theme.TextSecondary,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 4, 4, 6),
        };
        items.Add(_hotkeyStatus);
        var desc = Hint(Properties.Resources.opt_hotkey_desc);
        desc.Margin = new Thickness(4, 0, 4, 0);
        items.Add(desc);

        return TabPage(items.ToArray());
    }

    private static TextBlock WithBottomGap(TextBlock block)
    {
        block.Margin = new Thickness(block.Margin.Left, block.Margin.Top, block.Margin.Right, 12);
        return block;
    }

    private UIElement BuildTranslateTab()
    {
        _ocrBackend = CreateCombo();
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_auto, Tag = OcrBackendKind.Auto });
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_cpu, Tag = OcrBackendKind.Cpu });
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_vulkan, Tag = OcrBackendKind.Vulkan });
        _prewarmOcr = CreateToggle(Properties.Resources.opt_prewarm_ocr_label);

        _provider = CreateCombo();
        _provider.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_tr_provider_firefox_nmt, Tag = TranslatorProvider.FirefoxNmt });
        _provider.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_tr_provider_off, Tag = TranslatorProvider.Off });
        _provider.SelectionChanged += (_, _) => UpdateTranslateVisibility();

        _targetLang = CreateTextBox();
        _targetLang.Width = 170;
        _targetLang.HorizontalAlignment = HorizontalAlignment.Right;
        _firefoxNmtPanel = BuildFirefoxNmtCard();

        _translationCache = CreateToggle(Properties.Resources.opt_tr_cache_label);
        _prewarmTranslator = CreateToggle(Properties.Resources.opt_prewarm_translator_label);
        _translationCacheStatus = Hint(string.Empty);
        _localApiEnabled = CreateToggle(Properties.Resources.opt_local_api_enabled_label);
        _localApiEnabled.Checked += (_, _) => OnLocalApiEnabledChanged();
        _localApiEnabled.Unchecked += (_, _) => OnLocalApiEnabledChanged();
        _localApiPort = NumberBox();
        _localApiPort.TextChanged += (_, _) => UpdateLocalApiStatus();
        _localApiToken = CreateTextBox(readOnly: true);
        _localApiToken.TextChanged += (_, _) => UpdateLocalApiStatus();
        ClipboardService.AttachExcludedCopy(_localApiToken);
        _localApiTokenMasked = new PasswordBox
        {
            IsEnabled = true,
            MinHeight = 32,
            Padding = new Thickness(10, 5, 10, 5),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = _theme.ControlBg,
            Foreground = _theme.TextPrimary,
            CaretBrush = _theme.TextPrimary,
            BorderBrush = _theme.ControlBorder,
            BorderThickness = new Thickness(1),
        };
        _localApiTokenMasked.PasswordChanged += (_, _) => UpdateLocalApiStatus();
        _tokenVisible = false;
        _localApiOrigins = CreateTextBox();
        _localApiStatus = Hint(string.Empty);

        return TabPage(
            SectionHeader(Properties.Resources.settings_section_ocr),
            SettingsCard(
                SettingsRow("\uE7F4", Properties.Resources.opt_ocr_backend_label, _ocrBackend, Properties.Resources.opt_ocr_backend_desc)),
            SettingsCard(
                SettingsRow("\uE945", Properties.Resources.opt_prewarm_ocr_label, _prewarmOcr, Properties.Resources.opt_prewarm_ocr_desc)),
            SectionHeader(Properties.Resources.settings_section_translate),
            SettingsCard(
                SettingsRow("\uE8C1", StripEnginePrefix(Properties.Resources.opt_tr_provider_label, "翻译", "Translate"), _provider, Properties.Resources.settings_tr_fold_hint)),
            SettingsCard(
                SettingsRow("\uF2B7", StripEnginePrefix(Properties.Resources.opt_tr_lang_label, "翻译", "Translate"), _targetLang)),
            SettingsCard(
                SettingsRow("\uE945", Properties.Resources.opt_prewarm_translator_label, _prewarmTranslator, Properties.Resources.opt_prewarm_translator_desc)),
            SettingsCard(
                SettingsRow("\uE81C", Properties.Resources.opt_tr_cache_label, _translationCache, Properties.Resources.opt_tr_cache_desc),
                new StackPanel { Margin = new Thickness(30, 8, 0, 0), Children = { BuildTranslationCacheRow(), _translationCacheStatus } }),
            _firefoxNmtPanel,
            SectionHeader(Properties.Resources.settings_local_api_section),
            SettingsCard(
                SettingsRow("\uE968", Properties.Resources.opt_local_api_enabled_label, _localApiEnabled, Properties.Resources.opt_local_api_enabled_desc)),
            SettingsCard(
                SettingsRow("\uE8F1", Properties.Resources.opt_local_api_port_label, _localApiPort, Properties.Resources.opt_local_api_port_desc)),
            SettingsCard(
                Field(Properties.Resources.opt_local_api_token_label, BuildLocalApiTokenRow(), Properties.Resources.opt_local_api_token_desc)),
            SettingsCard(
                Field(Properties.Resources.opt_local_api_origins_label, _localApiOrigins, Properties.Resources.opt_local_api_origins_desc)),
            BuildLocalApiStatusPanel());
    }

    private UIElement BuildLocalApiTokenRow()
    {
        var copy = SecondaryButton(Properties.Resources.settings_local_api_copy);
        copy.Margin = new Thickness(8, 0, 0, 0);
        copy.Click += (_, _) =>
        {
            try
            {
                ClipboardService.CopyText(TokenText);
                ShowLocalApiFeedback(Properties.Resources.settings_local_api_copied_token, isError: false);
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip local API token copy failed: {ex.Message}", typeof(SnipSettingsWindow));
            }
        };
        DockPanel.SetDock(copy, Dock.Right);

        var regenerate = SecondaryButton(Properties.Resources.settings_local_api_regenerate);
        regenerate.Margin = new Thickness(8, 0, 0, 0);
        regenerate.Click += (_, _) => TokenText = LocalTranslationApi.GenerateToken();
        DockPanel.SetDock(regenerate, Dock.Right);

        _localApiTokenToggle = SecondaryButton(Properties.Resources.settings_local_api_show_token);
        _localApiTokenToggle.Margin = new Thickness(8, 0, 0, 0);
        _localApiTokenToggle.Click += (_, _) => SetTokenVisible(!_tokenVisible);
        DockPanel.SetDock(_localApiTokenToggle, Dock.Right);

        // Masked by default: a shoulder-surfed or screenshotted settings
        // window must not leak the bearer token. The plain editor only
        // appears after an explicit Show.
        var editors = new Grid();
        editors.Children.Add(_localApiTokenMasked);
        editors.Children.Add(_localApiToken);
        SetTokenVisible(false);

        var row = new DockPanel();
        row.Children.Add(copy);
        row.Children.Add(regenerate);
        row.Children.Add(_localApiTokenToggle);
        row.Children.Add(editors);
        return row;
    }

    private UIElement BuildLocalApiStatusPanel()
    {
        _localApiDot = new System.Windows.Shapes.Ellipse
        {
            Width = 9,
            Height = 9,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Fill = _theme.TextTertiary,
        };

        var restart = SecondaryButton(Properties.Resources.settings_local_api_restart);
        restart.Padding = new Thickness(8, 2, 8, 2);
        restart.FontSize = 11.5;
        restart.Margin = new Thickness(0, 0, 6, 0);
        restart.Click += (_, _) => ApplyLocalApiFromUi();

        var testBtn = SecondaryButton(Properties.Resources.settings_local_api_test);
        testBtn.Padding = new Thickness(8, 2, 8, 2);
        testBtn.FontSize = 11.5;
        testBtn.Margin = new Thickness(0, 0, 6, 0);
        testBtn.Click += (_, _) => SafeFireAndForget.Run(() => TestLocalApiHealthAsync(), "SnipSettingsWindow.TestLocalApiHealthAsync", typeof(SnipSettingsWindow));

        var refresh = SecondaryButton(Properties.Resources.settings_local_api_refresh);
        refresh.Padding = new Thickness(8, 2, 8, 2);
        refresh.FontSize = 11.5;
        refresh.Click += (_, _) => UpdateLocalApiStatus();

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal };
        headerActions.Children.Add(restart);
        headerActions.Children.Add(testBtn);
        headerActions.Children.Add(refresh);
        DockPanel.SetDock(headerActions, Dock.Right);

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        headerRow.Children.Add(headerActions);
        headerRow.Children.Add(_localApiDot);
        headerRow.Children.Add(new TextBlock
        {
            Text = Properties.Resources.settings_local_api_panel_title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Foreground = _theme.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        });

        _localApiStatus.Margin = new Thickness(0, 0, 0, 4);
        _localApiMetrics = Hint(string.Empty);
        _localApiMetrics.Margin = new Thickness(0, 0, 0, 8);

        _localApiEndpoints = new TextBlock
        {
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 11.5,
            Foreground = _theme.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
        };

        var copyImme = SecondaryButton(Properties.Resources.settings_local_api_copy_imme);
        copyImme.Padding = new Thickness(8, 3, 8, 3);
        copyImme.FontSize = 11.5;
        copyImme.Margin = new Thickness(0, 0, 8, 0);
        copyImme.Click += (_, _) => CopyLocalApiEndpoint("imme");

        var copyDeeplx = SecondaryButton(Properties.Resources.settings_local_api_copy_deeplx);
        copyDeeplx.Padding = new Thickness(8, 3, 8, 3);
        copyDeeplx.FontSize = 11.5;
        copyDeeplx.Click += (_, _) => CopyLocalApiEndpoint("deeplx");

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
        btnRow.Children.Add(copyImme);
        btnRow.Children.Add(copyDeeplx);

        _localApiFeedback = new TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        var panel = new StackPanel();
        panel.Children.Add(headerRow);
        panel.Children.Add(_localApiStatus);
        panel.Children.Add(_localApiMetrics);
        panel.Children.Add(new TextBlock
        {
            Text = Properties.Resources.settings_local_api_endpoints_title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextSecondary,
        });
        panel.Children.Add(_localApiEndpoints);
        panel.Children.Add(btnRow);
        panel.Children.Add(_localApiFeedback);

        return new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 4),
            Child = panel,
        };
    }

    private void CopyLocalApiEndpoint(string kind)
    {
        int port = int.TryParse(_localApiPort?.Text?.Trim(), out int p) && p is >= 1024 and <= 65535 ? p : 17853;

        // Header-only auth: never embed the token in the copied URL (URLs
        // leak into logs/history). Clients send it separately as
        // "Authorization: Bearer <token>"; copy it with the token row above.
        string url = kind == "deeplx"
            ? $"http://127.0.0.1:{port}/deeplx/translate"
            : $"http://127.0.0.1:{port}/imme";
        try
        {
            ClipboardService.CopyText(url);
            ShowLocalApiFeedback(Properties.Resources.settings_local_api_copied_url, isError: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip local API endpoint copy failed: {ex.Message}", typeof(SnipSettingsWindow));
        }
    }

    private void OnLocalApiEnabledChanged()
    {
        if (_suppressApiLiveApply)
        {
            UpdateLocalApiStatus();
            return;
        }

        if (_localApiEnabled.IsChecked == true && string.IsNullOrWhiteSpace(TokenText) && !_draft.LocalApiTokenUndecryptable)
        {
            TokenText = LocalTranslationApi.GenerateToken();
        }

        ApplyLocalApiFromUi();
    }

    private void ApplyLocalApiFromUi()
    {
        _draft.LocalApiEnabled = _localApiEnabled.IsChecked == true;
        _draft.LocalApiPort = int.TryParse(
            _localApiPort.Text?.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out int port)
            ? Math.Clamp(port, 1024, 65535)
            : _draft.LocalApiPort;
        _draft.LocalApiToken = TokenText.Trim();
        if (!string.IsNullOrEmpty(_draft.LocalApiToken))
        {
            _draft.LocalApiTokenUndecryptable = false;
        }

        if (_draft.LocalApiEnabled && string.IsNullOrEmpty(_draft.LocalApiToken) && !_draft.LocalApiTokenUndecryptable)
        {
            _draft.LocalApiToken = LocalTranslationApi.GenerateToken();
            TokenText = _draft.LocalApiToken;
        }

        _draft.LocalApiAllowedOrigins = _localApiOrigins.Text?.Trim() ?? string.Empty;

        // Guarded: live-applying from a window that outlived plugin
        // Dispose must not resurrect the local API past teardown.
        LocalTranslationApi.TryApplyUnlessStopped(_draft);
        UpdateLocalApiStatus();
    }

    private async System.Threading.Tasks.Task TestLocalApiHealthAsync()
    {
        int port = int.TryParse(_localApiPort?.Text?.Trim(), out int p) && p is >= 1024 and <= 65535 ? p : 17853;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            string body = await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/health")).ConfigureAwait(true);
            sw.Stop();
            ShowLocalApiFeedback($"✓ 200 OK ({sw.ElapsedMilliseconds} ms): {body}", isError: false);
        }
        catch (Exception ex)
        {
            sw.Stop();
            ShowLocalApiFeedback($"✗ {ex.Message}", isError: true);
        }
    }

    private void ShowLocalApiFeedback(string message, bool isError)
    {
        if (_localApiFeedback == null)
        {
            return;
        }

        _localApiFeedback.Text = message;
        _localApiFeedback.Foreground = isError ? _theme.ErrorText : _theme.SuccessText;
        _localApiFeedback.Visibility = Visibility.Visible;
    }

    private void UpdateLocalApiStatus()
    {
        if (_localApiStatus == null)
        {
            return;
        }

        var status = LocalTranslationApi.GetStatus();
        int port = status.Running && status.Port > 0
            ? status.Port
            : (int.TryParse(_localApiPort?.Text?.Trim(), out int p) && p is >= 1024 and <= 65535 ? p : 17853);

        if (_localApiEnabled.IsChecked != true)
        {
            _localApiDot.Fill = _theme.TextTertiary;
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_disabled;
            _localApiStatus.Foreground = _theme.TextSecondary;
            _localApiMetrics.Text = string.Empty;
        }
        else if (status.Running)
        {
            _localApiDot.Fill = _theme.SuccessText;
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_running.Replace(
                "{0}",
                status.BaseUrl ?? $"http://127.0.0.1:{port}",
                StringComparison.Ordinal);
            _localApiStatus.Foreground = _theme.SuccessText;

            string uptime = status.StartedAtUtc.HasValue
                ? FormatUptime(DateTime.UtcNow - status.StartedAtUtc.Value)
                : "-";
            _localApiMetrics.Text = Properties.Resources.settings_local_api_metrics
                .Replace("{0}", status.TotalRequests.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)
                .Replace("{1}", status.TranslatedSegments.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)
                .Replace("{2}", uptime, StringComparison.Ordinal);
        }
        else if (!string.IsNullOrWhiteSpace(status.Error))
        {
            _localApiDot.Fill = _theme.ErrorText;
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_error.Replace(
                "{0}",
                status.Error,
                StringComparison.Ordinal);
            _localApiStatus.Foreground = _theme.ErrorText;
            _localApiMetrics.Text = string.Empty;
        }
        else
        {
            _localApiDot.Fill = _theme.WarningText;
            _localApiStatus.Text = Properties.Resources.settings_local_api_pending_save;
            _localApiStatus.Foreground = _theme.WarningText;
            _localApiMetrics.Text = string.Empty;
        }

        if (_localApiEndpoints != null)
        {
            _localApiEndpoints.Text =
                $"GET  http://127.0.0.1:{port}/health\n" +
                $"POST http://127.0.0.1:{port}/translate  |  /translate/batch\n" +
                $"POST http://127.0.0.1:{port}/imme\n" +
                $"POST http://127.0.0.1:{port}/kiss  |  /hcfy\n" +
                $"POST http://127.0.0.1:{port}/deeplx/translate\n" +
                Properties.Resources.settings_local_api_auth_hint;
        }
    }

    private static string FormatUptime(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m");
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s");
        }

        return string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{Math.Max(0, (int)elapsed.TotalSeconds)}s");
    }

    private UIElement BuildTranslationCacheRow()
    {
        var clear = SecondaryButton(Properties.Resources.settings_tr_cache_clear);
        clear.Click += (_, _) =>
        {
            TranslationMemory.Clear();
            UpdateTranslationCacheStatus(cleared: true);
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(clear);
        return panel;
    }

    private UIElement BuildHistoryRow()
    {
        var clear = SecondaryButton(Properties.Resources.settings_history_clear);

        // Clear/Count take the store's cross-process lock (bounded wait);
        // keep them off the UI thread so a slow peer cannot freeze settings.
        clear.Click += (_, _) =>
        {
            if (System.Windows.MessageBox.Show(
                    Properties.Resources.settings_history_clear + "?",
                    Properties.Resources.settings_history_clear,
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            SafeFireAndForget.Run(
            async () =>
                {
                    bool cleared = await System.Threading.Tasks.Task.Run(
                        () => ScreenshotHistoryStore.Default.Clear()).ConfigureAwait(true);

                    // Clear reports failure on cross-process lock timeout /
                    // index write error (nothing was deleted); the status
                    // must say so instead of claiming the history is gone.
                    UpdateHistoryStatus(cleared: cleared, clearFailed: !cleared);
            },
            "SnipSettingsWindow.ClearHistory",
            typeof(SnipSettingsWindow));
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(clear);
        return panel;
    }

    private void UpdateHistoryStatus(bool cleared, bool clearFailed = false)
    {
        if (_historyStatus == null)
        {
            return;
        }

        string template = clearFailed
            ? Properties.Resources.settings_history_clear_failed
            : cleared
                ? Properties.Resources.settings_history_cleared
                : Properties.Resources.settings_history_count;
        var status = _historyStatus;
        SafeFireAndForget.Run(
            async () =>
            {
                int count = await System.Threading.Tasks.Task.Run(
                    () => ScreenshotHistoryStore.Default.Count).ConfigureAwait(true);
                status.Text = template.Replace(
                    "{0}",
                    count.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    StringComparison.Ordinal);
            },
            "SnipSettingsWindow.UpdateHistoryStatus",
            typeof(SnipSettingsWindow));
    }

    private void UpdateTranslationCacheStatus(bool cleared)
    {
        if (_translationCacheStatus == null)
        {
            return;
        }

        string template = cleared
            ? Properties.Resources.settings_tr_cache_cleared
            : Properties.Resources.settings_tr_cache_count;
        _translationCacheStatus.Text = template.Replace(
            "{0}",
            TranslationMemory.Count.ToString(System.Globalization.CultureInfo.CurrentCulture),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Drops the engine prefixes the PowerToys settings page needs
    /// for flat lists; inside an engine card the header already says which engine it is.
    /// </summary>
    private static string StripEnginePrefix(string label, params string[] engines)
    {
        if (string.IsNullOrEmpty(label) || engines == null)
        {
            return label;
        }

        foreach (var engine in engines)
        {
            if (string.IsNullOrEmpty(engine))
            {
                continue;
            }

            string prefix = engine + " · ";
            if (label.StartsWith(prefix, StringComparison.Ordinal))
            {
                return label[prefix.Length..];
            }

            prefix = engine + " ";
            if (label.StartsWith(prefix, StringComparison.Ordinal))
            {
                return label[prefix.Length..];
            }
        }

        return label;
    }

    private Border BuildFirefoxNmtCard()
    {
        _fnmtModelDir = CreateTextBox();
        _fnmtSourceLang = BuildFirefoxNmtSourceCombo();
        _fnmtOfflineMode = CreateToggle(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_offline_label, "Firefox NMT"));
        _fnmtIdleUnload = NumberBox();

        _fnmtInstalledPacksPanel = new StackPanel();
        var packsBox = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = _fnmtInstalledPacksPanel,
        };

        _fnmtDownloadPair = CreateCombo();
        PopulateDefaultFirefoxNmtPairs();

        _fnmtDownloadBtn = SecondaryButton(Properties.Resources.settings_fnmt_packs_download);
        _fnmtDownloadBtn.Margin = new Thickness(8, 0, 0, 0);
        _fnmtDownloadBtn.Click += (_, _) =>
        {
            // While a download runs the button is its Cancel button.
            if (_modelDownloadCts != null)
            {
                _modelDownloadCts.Cancel();
                return;
            }

            SafeFireAndForget.Run(() => DownloadSelectedFirefoxNmtPackAsync(), "SnipSettingsWindow.DownloadSelectedFirefoxNmtPackAsync", typeof(SnipSettingsWindow));
        };

        _fnmtRefreshPacksBtn = SecondaryButton(Properties.Resources.settings_fnmt_packs_refresh);
        _fnmtRefreshPacksBtn.Margin = new Thickness(8, 0, 0, 0);
        _fnmtRefreshPacksBtn.Click += (_, _) => SafeFireAndForget.Run(() => RefreshFirefoxNmtRegistryAsync(), "SnipSettingsWindow.RefreshFirefoxNmtRegistryAsync", typeof(SnipSettingsWindow));

        DockPanel.SetDock(_fnmtRefreshPacksBtn, Dock.Right);
        DockPanel.SetDock(_fnmtDownloadBtn, Dock.Right);
        var downloadRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        downloadRow.Children.Add(_fnmtRefreshPacksBtn);
        downloadRow.Children.Add(_fnmtDownloadBtn);
        downloadRow.Children.Add(_fnmtDownloadPair);

        _fnmtPackStatus = Hint(string.Empty);

        return SettingsCard(
            SectionHeader(Properties.Resources.settings_fnmt_section),
            WithBottomGap(Hint(Properties.Resources.settings_fnmt_subtitle)),
            Field(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_dir_label, "Firefox NMT"), BuildFirefoxNmtDirRow(), Properties.Resources.opt_tr_fnmt_dir_desc),
            SettingsRow("\uF2B7", StripEnginePrefix(Properties.Resources.opt_tr_fnmt_src_label, "Firefox NMT"), _fnmtSourceLang, Properties.Resources.opt_tr_fnmt_src_desc),
            new Border { Height = 10 },
            SettingsRow("\uE704", StripEnginePrefix(Properties.Resources.opt_tr_fnmt_offline_label, "Firefox NMT"), _fnmtOfflineMode, Properties.Resources.opt_tr_fnmt_offline_desc),
            new Border { Height = 10 },
            SettingsRow("\uE823", StripEnginePrefix(Properties.Resources.opt_tr_fnmt_idle_label, "Firefox NMT"), _fnmtIdleUnload, Properties.Resources.opt_tr_fnmt_idle_desc),
            new Border { Height = 10 },
            BuildFirefoxNmtUnloadRow(),
            Field(Properties.Resources.settings_fnmt_packs_title, packsBox),
            downloadRow,
            _fnmtPackStatus);
    }

    private UIElement BuildFirefoxNmtDirRow()
    {
        var open = SecondaryButton(Properties.Resources.settings_fnmt_open_dir);
        open.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(open, Dock.Right);
        open.Click += (_, _) => OpenFirefoxNmtDir();

        var browse = SecondaryButton(Properties.Resources.settings_browse);
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        browse.Click += (_, _) => BrowseFirefoxNmtDir();

        var row = new DockPanel();
        row.Children.Add(open);
        row.Children.Add(browse);
        row.Children.Add(_fnmtModelDir);
        return row;
    }

    private ComboBox BuildFirefoxNmtSourceCombo()
    {
        var combo = CreateCombo();
        combo.Items.Add(new ComboBoxItem { Content = Properties.Resources.settings_fnmt_src_auto, Tag = "auto" });
        string[] common = ["en", "zh-Hans", "zh-Hant", "ja", "ko", "fr", "de", "es", "ru", "pt", "it", "vi", "ar"];
        foreach (string code in common)
        {
            combo.Items.Add(new ComboBoxItem { Content = code, Tag = code });
        }

        return combo;
    }

    private UIElement BuildFirefoxNmtUnloadRow()
    {
        var unload = SecondaryButton(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_unload_label, "Firefox NMT"));
        unload.Margin = new Thickness(0, 0, 0, 12);
        unload.HorizontalAlignment = HorizontalAlignment.Left;
        unload.Click += (_, _) => SafeFireAndForget.Run(
            async () =>
        {
            unload.IsEnabled = false;
            try
            {
                await FirefoxNmtTranslatorCache.UnloadAsync();
                if (IsVisible)
                {
                    MessageBox.Show(
                        Properties.Resources.opt_tr_fnmt_unload_done,
                        Title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip FirefoxNmt unload failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
                if (IsVisible)
                {
                    MessageBox.Show(ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                unload.IsEnabled = true;
            }
            },
            "SnipSettingsWindow.UnloadFirefoxNmt",
            typeof(SnipSettingsWindow));

        return unload;
    }

    private UIElement BuildAboutTab()
    {
        var version = ReadPluginVersion();

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = Properties.Resources.plugin_name,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextPrimary,
            Margin = new Thickness(0, 0, 0, 6),
        });
        header.Children.Add(new TextBlock
        {
            Text = $"{Properties.Resources.settings_about_version}: {version}",
            FontSize = 12.5,
            Foreground = _theme.TextSecondary,
        });
        header.Children.Add(new TextBlock
        {
            Text = $"{Properties.Resources.settings_about_author}: Jotaro2025",
            FontSize = 12.5,
            Foreground = _theme.TextSecondary,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var linkBlock = new TextBlock { Margin = new Thickness(0, 0, 0, 12), Foreground = _theme.TextPrimary };
        var link = new Hyperlink(new System.Windows.Documents.Run(GitHubUrl))
        {
            NavigateUri = new Uri(GitHubUrl),
            Foreground = _theme.Accent,
        };
        link.RequestNavigate += (_, e) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                // Ignore launch failures in About (logged for diagnostics).
                Log.Exception($"Snip settings: open GitHub link failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
            }

            e.Handled = true;
        };
        linkBlock.Inlines.Add(new System.Windows.Documents.Run(Properties.Resources.settings_about_github + ": "));
        linkBlock.Inlines.Add(link);

        return TabPage(
            SectionHeader(Properties.Resources.settings_section_about),
            SettingsCard(header, linkBlock));
    }
}
