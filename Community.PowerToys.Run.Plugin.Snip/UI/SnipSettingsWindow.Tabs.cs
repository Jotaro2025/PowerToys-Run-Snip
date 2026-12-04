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

        _saveDir = CreateTextBox();
        _copyAfter = new CheckBox
        {
            Content = Properties.Resources.opt_copy_label,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _autoSave = new CheckBox
        {
            Content = Properties.Resources.opt_autosave_label,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _delayMs = NumberBox();
        _scrollIntervalMs = NumberBox();
        _scrollMaxTiles = NumberBox();

        _ocrEngine = CreateCombo();
        _ocrEngine.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_engine_auto, Tag = OcrEngineKind.Auto });
        _ocrEngine.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_engine_wechat, Tag = OcrEngineKind.WeChat });
        _ocrEngine.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_engine_windows, Tag = OcrEngineKind.Windows });
        _ocrEngine.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_engine_paddle, Tag = OcrEngineKind.SimdPaddle });

        _windowsOcrLang = CreateCombo();
        _windowsOcrLang.Items.Add(new ComboBoxItem
        {
            Content = Properties.Resources.opt_windows_ocr_lang_auto,
            Tag = "auto",
        });
        foreach (var tag in WindowsOcrService.GetInstalledLanguageTags())
        {
            _windowsOcrLang.Items.Add(new ComboBoxItem { Content = tag, Tag = tag });
        }

        _ocrBackend = CreateCombo();
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_auto, Tag = OcrBackendKind.Auto });
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_cpu, Tag = OcrBackendKind.Cpu });
        _ocrBackend.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_ocr_backend_vulkan, Tag = OcrBackendKind.Vulkan });

        _prewarmOcr = new CheckBox
        {
            Content = Properties.Resources.opt_prewarm_ocr_label,
        };

        return TabPage(
            Card(
                SectionHeader(Properties.Resources.settings_section_interface),
                Field(Properties.Resources.opt_ui_lang_label, _uiLanguage, Properties.Resources.opt_ui_lang_desc)),
            Card(
                SectionHeader(Properties.Resources.settings_section_capture),
                Field(Properties.Resources.opt_save_dir_label, _saveDir, Properties.Resources.opt_save_dir_desc),
                Field(null, _copyAfter),
                Field(null, _autoSave),
                Field(Properties.Resources.opt_delay_label, _delayMs, Properties.Resources.opt_delay_desc)),
            Card(
                SectionHeader(Properties.Resources.settings_section_scroll),
                Field(Properties.Resources.opt_scroll_interval_label, _scrollIntervalMs, Properties.Resources.opt_scroll_interval_desc),
                Field(Properties.Resources.opt_scroll_maxtiles_label, _scrollMaxTiles, Properties.Resources.opt_scroll_maxtiles_desc)),
            Card(
                SectionHeader(Properties.Resources.settings_section_ocr),
                Field(Properties.Resources.opt_ocr_engine_label, _ocrEngine, Properties.Resources.opt_ocr_engine_desc),
                Field(Properties.Resources.opt_ocr_backend_label, _ocrBackend, Properties.Resources.opt_ocr_backend_desc),
                Field(null, _prewarmOcr, Properties.Resources.opt_prewarm_ocr_desc),
                Field(Properties.Resources.opt_windows_ocr_lang_label, _windowsOcrLang, Properties.Resources.opt_windows_ocr_lang_desc)));
    }

    private UIElement BuildHotkeyTab()
    {
        _hotkeyBox = CreateTextBox(readOnly: true);
        _hotkeyBox.PreviewKeyDown += OnHotkeyPreviewKeyDown;

        var clear = SecondaryButton(Properties.Resources.settings_hotkey_clear);
        clear.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(clear, Dock.Right);

        var row = new DockPanel();
        row.Children.Add(clear);
        row.Children.Add(_hotkeyBox);
        clear.Click += (_, _) =>
        {
            _hotkeyBox.Text = string.Empty;
            _hotkeyStatus.Text = Properties.Resources.settings_hotkey_disabled;
            _hotkeyStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        };

        _hotkeyStatus = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 10),
        };

        return TabPage(
            Card(
                SectionHeader(Properties.Resources.settings_section_hotkey),
                WithBottomGap(Hint(Properties.Resources.settings_hotkey_hint)),
                Field(Properties.Resources.opt_hotkey_label, row),
                _hotkeyStatus,
                Hint(Properties.Resources.opt_hotkey_desc)));
    }

    private static TextBlock WithBottomGap(TextBlock block)
    {
        block.Margin = new Thickness(block.Margin.Left, block.Margin.Top, block.Margin.Right, 12);
        return block;
    }

    private UIElement BuildTranslateTab()
    {
        _provider = CreateCombo();
        _provider.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_tr_provider_firefox_nmt, Tag = TranslatorProvider.FirefoxNmt });
        _provider.Items.Add(new ComboBoxItem { Content = Properties.Resources.opt_tr_provider_off, Tag = TranslatorProvider.Off });
        _provider.SelectionChanged += (_, _) => UpdateTranslateVisibility();

        _targetLang = CreateTextBox();
        _firefoxNmtPanel = BuildFirefoxNmtCard();

        _translationCache = new CheckBox
        {
            Content = Properties.Resources.opt_tr_cache_label,
        };
        _prewarmTranslator = new CheckBox
        {
            Content = Properties.Resources.opt_prewarm_translator_label,
        };
        _translationCacheStatus = Hint(string.Empty);
        _localApiEnabled = new CheckBox
        {
            Content = Properties.Resources.opt_local_api_enabled_label,
        };
        _localApiPort = NumberBox();
        _localApiToken = CreateTextBox(readOnly: true);
        _localApiOrigins = CreateTextBox();
        _localApiStatus = Hint(string.Empty);

        return TabPage(
            Card(
                SectionHeader(Properties.Resources.settings_section_translate),
                Field(StripEnginePrefix(Properties.Resources.opt_tr_provider_label, "翻译"), _provider, Properties.Resources.settings_tr_fold_hint),
                Field(StripEnginePrefix(Properties.Resources.opt_tr_lang_label, "翻译"), _targetLang),
                Field(null, _prewarmTranslator, Properties.Resources.opt_prewarm_translator_desc),
                Field(null, _translationCache),
                Field(null, BuildTranslationCacheRow(), Properties.Resources.opt_tr_cache_desc),
                _translationCacheStatus),
            _firefoxNmtPanel,
            Card(
                SectionHeader(Properties.Resources.settings_local_api_section),
                Field(null, _localApiEnabled, Properties.Resources.opt_local_api_enabled_desc),
                Field(Properties.Resources.opt_local_api_port_label, _localApiPort, Properties.Resources.opt_local_api_port_desc),
                Field(Properties.Resources.opt_local_api_token_label, BuildLocalApiTokenRow(), Properties.Resources.opt_local_api_token_desc),
                Field(Properties.Resources.opt_local_api_origins_label, _localApiOrigins, Properties.Resources.opt_local_api_origins_desc),
                _localApiStatus));
    }

    private UIElement BuildLocalApiTokenRow()
    {
        var copy = SecondaryButton(Properties.Resources.settings_local_api_copy);
        copy.Margin = new Thickness(8, 0, 0, 0);
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_localApiToken.Text ?? string.Empty);
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip local API token copy failed: {ex.Message}", typeof(SnipSettingsWindow));
            }
        };
        DockPanel.SetDock(copy, Dock.Right);

        var regenerate = SecondaryButton(Properties.Resources.settings_local_api_regenerate);
        regenerate.Margin = new Thickness(8, 0, 0, 0);
        regenerate.Click += (_, _) => _localApiToken.Text = LocalTranslationApi.GenerateToken();
        DockPanel.SetDock(regenerate, Dock.Right);

        var row = new DockPanel();
        row.Children.Add(copy);
        row.Children.Add(regenerate);
        row.Children.Add(_localApiToken);
        return row;
    }

    private void UpdateLocalApiStatus()
    {
        if (_localApiStatus == null)
        {
            return;
        }

        var status = LocalTranslationApi.GetStatus();
        if (_localApiEnabled.IsChecked != true)
        {
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_disabled;
            _localApiStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        }
        else if (status.Running)
        {
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_running.Replace(
                "{0}",
                status.Address ?? string.Empty,
                StringComparison.Ordinal);
            _localApiStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        }
        else
        {
            _localApiStatus.Text = Properties.Resources.settings_local_api_status_error.Replace(
                "{0}",
                status.Error ?? string.Empty,
                StringComparison.Ordinal);
            _localApiStatus.Foreground = new SolidColorBrush(Color.FromRgb(180, 80, 40));
        }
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
    /// Drops the «HTTP ·» / «HyMT ·» / «翻译 ·» prefixes the PowerToys settings page needs
    /// for flat lists; inside an engine card the header already says which engine it is.
    /// </summary>
    private static string StripEnginePrefix(string label, string engine)
    {
        if (string.IsNullOrEmpty(label))
        {
            return label;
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

        return label;
    }

    private Border BuildFirefoxNmtCard()
    {
        _fnmtModelDir = CreateTextBox();
        _fnmtSourceLang = BuildFirefoxNmtSourceCombo();
        _fnmtOfflineMode = new CheckBox
        {
            Content = StripEnginePrefix(Properties.Resources.opt_tr_fnmt_offline_label, "Firefox NMT"),
        };
        _fnmtIdleUnload = NumberBox();

        _fnmtInstalledPacksPanel = new StackPanel();
        var packsBox = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xEA)),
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
        _fnmtDownloadBtn.Click += async (_, _) => await DownloadSelectedFirefoxNmtPackAsync();

        _fnmtRefreshPacksBtn = SecondaryButton(Properties.Resources.settings_fnmt_packs_refresh);
        _fnmtRefreshPacksBtn.Margin = new Thickness(8, 0, 0, 0);
        _fnmtRefreshPacksBtn.Click += async (_, _) => await RefreshFirefoxNmtRegistryAsync();

        DockPanel.SetDock(_fnmtRefreshPacksBtn, Dock.Right);
        DockPanel.SetDock(_fnmtDownloadBtn, Dock.Right);
        var downloadRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        downloadRow.Children.Add(_fnmtRefreshPacksBtn);
        downloadRow.Children.Add(_fnmtDownloadBtn);
        downloadRow.Children.Add(_fnmtDownloadPair);

        _fnmtPackStatus = Hint(string.Empty);

        return Card(
            SectionHeader(Properties.Resources.settings_fnmt_section),
            WithBottomGap(Hint(Properties.Resources.settings_fnmt_subtitle)),
            Field(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_dir_label, "Firefox NMT"), BuildFirefoxNmtDirRow(), Properties.Resources.opt_tr_fnmt_dir_desc),
            Field(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_src_label, "Firefox NMT"), _fnmtSourceLang, Properties.Resources.opt_tr_fnmt_src_desc),
            Field(null, _fnmtOfflineMode, Properties.Resources.opt_tr_fnmt_offline_desc),
            Field(StripEnginePrefix(Properties.Resources.opt_tr_fnmt_idle_label, "Firefox NMT"), _fnmtIdleUnload, Properties.Resources.opt_tr_fnmt_idle_desc),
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
        unload.Click += async (_, _) =>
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
        };

        return unload;
    }

    private UIElement BuildAboutTab()
    {
        var version = ReadPluginVersion();

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = Properties.Resources.plugin_name,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        });
        header.Children.Add(new TextBlock
        {
            Text = $"{Properties.Resources.settings_about_version}: {version}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108)),
        });
        header.Children.Add(new TextBlock
        {
            Text = $"{Properties.Resources.settings_about_author}: Jotaro2025",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108)),
            Margin = new Thickness(0, 2, 0, 0),
        });

        var linkBlock = new TextBlock { Margin = new Thickness(0, 0, 0, 12) };
        var link = new Hyperlink(new System.Windows.Documents.Run(GitHubUrl)) { NavigateUri = new Uri(GitHubUrl) };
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

        var note = new TextBlock
        {
            Text = Properties.Resources.settings_about_ocr_note,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(85, 85, 94)),
            Margin = new Thickness(0, 0, 0, 10),
        };

        return TabPage(Card(SectionHeader(Properties.Resources.settings_section_about), header, linkBlock, note));
    }
}
