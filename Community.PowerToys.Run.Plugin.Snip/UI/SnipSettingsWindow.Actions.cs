// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    private void LoadDraftIntoUi()
    {
        SelectUiLanguage(_draft.UiLanguage);
        _saveDir.Text = _draft.SaveDirectory ?? string.Empty;
        _fileNameTemplate.Text = _draft.FileNameTemplate ?? string.Empty;
        _jpegQuality.Text = _draft.JpegQuality.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateFileNamePreview();
        _textBackground.IsChecked = _draft.TextBackgroundEnabled;
        _textBackgroundColor.Text = _draft.TextBackgroundColorHex ?? "#000000";
        _textBackgroundOpacity.Text = _draft.TextBackgroundOpacityPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautify.IsChecked = _draft.BeautifyEnabled;
        _beautifyPadding.Text = _draft.BeautifyPadding.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautifyRadius.Text = _draft.BeautifyCornerRadius.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautifyShadow.IsChecked = _draft.BeautifyShadow;
        _beautifyBackground.Text = _draft.BeautifyBackgroundColorHex ?? string.Empty;
        _copyAfter.IsChecked = _draft.CopyAfterCapture;
        _autoSave.IsChecked = _draft.AutoSaveAfterCapture;
        _historyEnabled.IsChecked = _draft.HistoryEnabled;
        UpdateHistoryStatus(cleared: false);
        _delayMs.Text = _draft.CaptureDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _scrollIntervalMs.Text = _draft.ScrollIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _scrollMaxTiles.Text = _draft.ScrollMaxTiles.ToString(System.Globalization.CultureInfo.InvariantCulture);

        foreach (var action in HotkeyBindings.All)
        {
            if (_hotkeyBoxes.TryGetValue(action, out var box))
            {
                box.Text = HotkeyBindings.Get(_draft, action);
            }
        }

        UpdateHotkeyStatus();

        SelectOcrBackend(_draft.OcrBackend);
        _prewarmOcr.IsChecked = _draft.PrewarmOcrOnCapture;
        SelectProvider(_draft.TranslatorProvider);
        _targetLang.Text = _draft.TargetLanguage ?? string.Empty;
        _translationCache.IsChecked = _draft.TranslationCacheEnabled;
        _prewarmTranslator.IsChecked = _draft.PrewarmTranslatorOnTranslate;
        _suppressApiLiveApply = true;
        try
        {
            _localApiEnabled.IsChecked = _draft.LocalApiEnabled;
            _localApiPort.Text = _draft.LocalApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _localApiToken.Text = _draft.LocalApiToken ?? string.Empty;
            _localApiOrigins.Text = _draft.LocalApiAllowedOrigins ?? string.Empty;
        }
        finally
        {
            _suppressApiLiveApply = false;
        }

        UpdateLocalApiStatus();
        _fnmtModelDir.Text = _draft.FirefoxNmtModelDir ?? string.Empty;
        SelectFirefoxNmtSourceLanguage(_draft.FirefoxNmtSourceLanguage);
        _fnmtOfflineMode.IsChecked = _draft.FirefoxNmtOfflineMode;
        _fnmtIdleUnload.Text = _draft.FirefoxNmtIdleUnloadMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Translation-cache status and the installed-pack list do disk IO;
        // they load on first visit to the translate page (or now, when a
        // language-switch rebuild happens while that page is showing).
        _draftLoadedIntoUi = true;
        if (_selectedPageIndex == TranslatePageIndex)
        {
            EnsureTranslatePageData();
        }
    }

    /// <summary>Live preview of the file-name template at a sample 1920x1080 size.</summary>
    private void UpdateFileNamePreview()
    {
        if (_fileNamePreview == null || _fileNameTemplate == null)
        {
            return;
        }

        string name = ScreenshotFileSaver.BuildFileName(_fileNameTemplate.Text, 1920, 1080);
        _fileNamePreview.Text = Properties.Resources.settings_filename_preview
            .Replace("{0}", name, StringComparison.Ordinal);
    }

    private void OnSave(bool closeWindow)
    {
        if (!int.TryParse(_delayMs.Text?.Trim(), out var delay) || delay < 0)
        {
            delay = 150;
        }

        delay = Math.Min(2000, delay);

        // Format + intra-plugin duplicate check across all six actions.
        // Conflicts with other apps/PowerToys cannot be detected here; they
        // are reported by the registration notification after saving.
        var hotkeyErrors = HotkeyBindings.Validate(HotkeyBindingsFromUi());
        if (hotkeyErrors.Count > 0)
        {
            MessageBox.Show(
                string.Join("\n", hotkeyErrors.Select(HotkeyBindings.Describe)),
                Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            UpdateHotkeyStatus();
            return;
        }

        CaptureDraftFromUi(delay);

        if (!SnipSettingsPersister.Persist(SnipSettingsPersister.BuildPatchesFromSettings(_draft)))
        {
            MessageBox.Show(this, Properties.Resources.settings_save_failed, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _target.CopyFrom(_draft);
        _appliedOnce = true;
        UiLanguageHelper.Apply(_target.UiLanguage);

        // Guarded: saving from a window that outlived plugin Dispose must
        // not resurrect the local API past teardown.
        LocalTranslationApi.TryApplyUnlessStopped(_target);
        UpdateLocalApiStatus();

        // Apply must take effect now (hotkey registration, idle unload,
        // verbose logging, update check), not only when the dialog later
        // closes with Save: Apply-then-Cancel previously persisted the
        // settings while the running plugin kept the old hotkeys.
        try
        {
            _onApplied?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings onApplied failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
        }

        if (!closeWindow)
        {
            if (_footerStatus != null)
            {
                _footerStatus.Text = Properties.Resources.settings_applied;
            }

            return;
        }

        DialogResult = true;
        Close();
    }

    private void CaptureDraftFromUi(int delay)
    {
        _draft.SaveDirectory = _saveDir.Text?.Trim() ?? string.Empty;
        _draft.FileNameTemplate = _fileNameTemplate.Text?.Trim() ?? string.Empty;
        _draft.JpegQuality = int.TryParse(_jpegQuality.Text?.Trim(), out var jpegQuality)
            ? Math.Clamp(jpegQuality, 1, 100)
            : _draft.JpegQuality;
        _draft.TextBackgroundEnabled = _textBackground.IsChecked == true;
        _draft.TextBackgroundColorHex = string.IsNullOrWhiteSpace(_textBackgroundColor.Text)
            ? "#000000"
            : _textBackgroundColor.Text.Trim();
        _draft.TextBackgroundOpacityPercent = int.TryParse(_textBackgroundOpacity.Text?.Trim(), out var textBgOpacity)
            ? Math.Clamp(textBgOpacity, 0, 100)
            : _draft.TextBackgroundOpacityPercent;
        _draft.BeautifyEnabled = _beautify.IsChecked == true;
        _draft.BeautifyPadding = int.TryParse(_beautifyPadding.Text?.Trim(), out var beautifyPadding)
            ? Math.Clamp(beautifyPadding, 0, 256)
            : _draft.BeautifyPadding;
        _draft.BeautifyCornerRadius = int.TryParse(_beautifyRadius.Text?.Trim(), out var beautifyRadius)
            ? Math.Clamp(beautifyRadius, 0, 64)
            : _draft.BeautifyCornerRadius;
        _draft.BeautifyShadow = _beautifyShadow.IsChecked == true;
        _draft.BeautifyBackgroundColorHex = _beautifyBackground.Text?.Trim() ?? string.Empty;
        _draft.CopyAfterCapture = _copyAfter.IsChecked == true;
        _draft.AutoSaveAfterCapture = _autoSave.IsChecked == true;
        _draft.HistoryEnabled = _historyEnabled.IsChecked == true;
        _draft.CaptureDelayMs = delay;
        if (!int.TryParse(_scrollIntervalMs.Text?.Trim(), out var scrollInterval))
        {
            scrollInterval = _draft.ScrollIntervalMs;
        }

        _draft.ScrollIntervalMs = Math.Clamp(scrollInterval, 50, 1000);
        if (!int.TryParse(_scrollMaxTiles.Text?.Trim(), out var scrollMax))
        {
            scrollMax = _draft.ScrollMaxTiles;
        }

        _draft.ScrollMaxTiles = Math.Clamp(scrollMax, 10, 500);
        foreach (var action in HotkeyBindings.All)
        {
            string text = _hotkeyBoxes.TryGetValue(action, out var box)
                ? (box.Text ?? string.Empty).Trim()
                : HotkeyBindings.Get(_draft, action);
            HotkeyBindings.Set(_draft, action, HotkeyParser.Normalize(text));
        }

        // PaddleOCR is the only engine; persist the migrated value so a
        // legacy engine setting is overwritten on save.
        _draft.OcrEngine = OcrEngineKind.SimdPaddle;
        _draft.OcrBackend = SelectedOcrBackend();
        _draft.PrewarmOcrOnCapture = _prewarmOcr.IsChecked == true;
        _draft.TranslatorProvider = SelectedProvider();
        _draft.TargetLanguage = string.IsNullOrWhiteSpace(_targetLang.Text) ? "简体中文" : _targetLang.Text.Trim();
        _draft.TranslationCacheEnabled = _translationCache.IsChecked == true;
        _draft.PrewarmTranslatorOnTranslate = _prewarmTranslator.IsChecked == true;
        _draft.LocalApiEnabled = _localApiEnabled.IsChecked == true;
        _draft.LocalApiPort = int.TryParse(
            _localApiPort.Text?.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out int localApiPort)
            ? Math.Clamp(localApiPort, 1024, 65535)
            : _draft.LocalApiPort;
        _draft.LocalApiToken = _localApiToken.Text?.Trim() ?? string.Empty;
        if (_draft.LocalApiEnabled && string.IsNullOrEmpty(_draft.LocalApiToken))
        {
            _draft.LocalApiToken = LocalTranslationApi.GenerateToken();
            _localApiToken.Text = _draft.LocalApiToken;
        }

        _draft.LocalApiAllowedOrigins = _localApiOrigins.Text?.Trim() ?? string.Empty;
        var uiLang = SelectedUiLanguage();
        _draft.UiLanguage = uiLang == UiLanguageHelper.System ? string.Empty : uiLang;
        _draft.FirefoxNmtModelDir = _fnmtModelDir.Text?.Trim() ?? string.Empty;
        _draft.FirefoxNmtSourceLanguage = SelectedFirefoxNmtSourceLanguage();
        _draft.FirefoxNmtOfflineMode = _fnmtOfflineMode.IsChecked == true;
        if (!int.TryParse(_fnmtIdleUnload.Text?.Trim(), out var fnmtIdleUnload))
        {
            fnmtIdleUnload = _draft.FirefoxNmtIdleUnloadMinutes;
        }

        _draft.FirefoxNmtIdleUnloadMinutes = Math.Clamp(fnmtIdleUnload, 0, FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes);
    }

    private void OnUiLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageChanged || _uiLanguage == null)
        {
            return;
        }

        var next = SelectedUiLanguage();
        var current = UiLanguageHelper.Normalize(_draft.UiLanguage);
        if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase)
            || (next == UiLanguageHelper.System && string.IsNullOrWhiteSpace(_draft.UiLanguage)))
        {
            _draft.UiLanguage = next == UiLanguageHelper.System ? string.Empty : next;
            return;
        }

        // Keep other edits; apply culture and rebuild labels immediately.
        if (!int.TryParse(_delayMs.Text?.Trim(), out var delay) || delay < 0)
        {
            delay = _draft.CaptureDelayMs;
        }

        delay = Math.Min(2000, delay);
        CaptureDraftFromUi(delay);
        _draft.UiLanguage = next == UiLanguageHelper.System ? string.Empty : next;
        UiLanguageHelper.Apply(_draft.UiLanguage);

        _suppressLanguageChanged = true;
        try
        {
            BuildUi();
            LoadDraftIntoUi();
            UpdateTranslateVisibility();
        }
        finally
        {
            _suppressLanguageChanged = false;
        }
    }

    private void SelectUiLanguage(string uiLanguage)
    {
        var key = UiLanguageHelper.Normalize(uiLanguage);
        var wasSuppressed = _suppressLanguageChanged;
        _suppressLanguageChanged = true;
        try
        {
            for (var i = 0; i < _uiLanguage.Items.Count; i++)
            {
                if (_uiLanguage.Items[i] is ComboBoxItem item
                    && item.Tag is string tag
                    && string.Equals(tag, key, StringComparison.OrdinalIgnoreCase))
                {
                    _uiLanguage.SelectedIndex = i;
                    return;
                }
            }

            _uiLanguage.SelectedIndex = 0;
        }
        finally
        {
            _suppressLanguageChanged = wasSuppressed;
        }
    }

    private string SelectedUiLanguage()
    {
        if (_uiLanguage?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return UiLanguageHelper.Normalize(tag);
        }

        return UiLanguageHelper.System;
    }

    /// <summary>Current text of every hotkey box, keyed by action.</summary>
    private IReadOnlyDictionary<HotkeyAction, string> HotkeyBindingsFromUi()
    {
        var bindings = new Dictionary<HotkeyAction, string>();
        foreach (var action in HotkeyBindings.All)
        {
            bindings[action] = _hotkeyBoxes.TryGetValue(action, out var box)
                ? (box.Text ?? string.Empty).Trim()
                : HotkeyBindings.Get(_draft, action);
        }

        return bindings;
    }

    /// <summary>
    /// Live status under the hotkey rows: duplicate/invalid problems in red,
    /// otherwise the disabled note or the external-conflict disclaimer.
    /// </summary>
    private void UpdateHotkeyStatus()
    {
        if (_hotkeyStatus == null)
        {
            return;
        }

        var bindings = HotkeyBindingsFromUi();
        var errors = HotkeyBindings.Validate(bindings);
        if (errors.Count > 0)
        {
            _hotkeyStatus.Text = string.Join("\n", errors.Select(HotkeyBindings.Describe));
            _hotkeyStatus.Foreground = new SolidColorBrush(Color.FromRgb(180, 80, 60));
            return;
        }

        _hotkeyStatus.Foreground = _theme.TextSecondary;
        _hotkeyStatus.Text = bindings.Values.All(string.IsNullOrWhiteSpace)
            ? Properties.Resources.settings_hotkey_disabled
            : Properties.Resources.settings_hotkey_external_note;
    }

    private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HotkeyParser.IsModifierKey(key) || key == Key.Escape)
        {
            e.Handled = true;
            return;
        }

        if (key is Key.Back or Key.Delete)
        {
            box.Text = string.Empty;
            UpdateHotkeyStatus();
            e.Handled = true;
            return;
        }

        var mods = HotkeyParser.ModifiersFromKeyboard();
        if (mods == 0)
        {
            _hotkeyStatus.Text = Properties.Resources.settings_hotkey_need_modifier;
            _hotkeyStatus.Foreground = new SolidColorBrush(Color.FromRgb(180, 80, 60));
            e.Handled = true;
            return;
        }

        box.Text = HotkeyParser.Format(mods, key);
        UpdateHotkeyStatus();
        e.Handled = true;
    }

    private void UpdateTranslateVisibility()
    {
        var provider = SelectedProvider();
        _firefoxNmtPanel.Visibility = provider == TranslatorProvider.FirefoxNmt
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SelectOcrBackend(OcrBackendKind backend)
    {
        for (var i = 0; i < _ocrBackend.Items.Count; i++)
        {
            if (_ocrBackend.Items[i] is ComboBoxItem item && item.Tag is OcrBackendKind b && b == backend)
            {
                _ocrBackend.SelectedIndex = i;
                return;
            }
        }

        _ocrBackend.SelectedIndex = 0;
    }

    private OcrBackendKind SelectedOcrBackend()
        => _ocrBackend?.SelectedItem is ComboBoxItem item && item.Tag is OcrBackendKind b ? b : OcrBackendKind.Auto;

    private void SelectProvider(TranslatorProvider provider)
    {
        for (var i = 0; i < _provider.Items.Count; i++)
        {
            if (_provider.Items[i] is ComboBoxItem item && item.Tag is TranslatorProvider p && p == provider)
            {
                _provider.SelectedIndex = i;
                return;
            }
        }

        _provider.SelectedIndex = 0;
    }

    private TranslatorProvider SelectedProvider()
    {
        if (_provider.SelectedItem is ComboBoxItem item && item.Tag is TranslatorProvider p)
        {
            return p;
        }

        return TranslatorProvider.Off;
    }

    private void SelectFirefoxNmtSourceLanguage(string lang)
    {
        string want = string.IsNullOrWhiteSpace(lang) ? "auto" : lang.Trim();
        for (int i = 0; i < _fnmtSourceLang.Items.Count; i++)
        {
            if (_fnmtSourceLang.Items[i] is ComboBoxItem item
                && item.Tag is string t
                && t.Equals(want, StringComparison.OrdinalIgnoreCase))
            {
                _fnmtSourceLang.SelectedIndex = i;
                return;
            }
        }

        _fnmtSourceLang.Items.Add(new ComboBoxItem { Content = want, Tag = want });
        _fnmtSourceLang.SelectedIndex = _fnmtSourceLang.Items.Count - 1;
    }

    private string SelectedFirefoxNmtSourceLanguage()
        => _fnmtSourceLang?.SelectedItem is ComboBoxItem item && item.Tag is string t && !string.IsNullOrWhiteSpace(t)
            ? t
            : "auto";

    private string EffectiveFirefoxNmtModelDir()
        => FirefoxNmtTranslator.ResolveModelDir(_fnmtModelDir?.Text);

    private string EffectiveFirefoxNmtConfigDir()
    {
        string modelDir = EffectiveFirefoxNmtModelDir();
        return Path.Combine(Path.GetDirectoryName(modelDir) ?? modelDir, "config");
    }

    private void BrowseFirefoxNmtDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = StripEnginePrefix(Properties.Resources.opt_tr_fnmt_dir_label, "Firefox NMT"),
        };
        string current = EffectiveFirefoxNmtModelDir();
        if (Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _fnmtModelDir.Text = dialog.FolderName;
            RefreshInstalledFirefoxNmtPacks();
        }
    }

    private void OpenFirefoxNmtDir()
    {
        string dir = EffectiveFirefoxNmtModelDir();
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Open FirefoxNmt folder failed: {ex.Message}", typeof(SnipSettingsWindow));
        }
    }

    private void PopulateDefaultFirefoxNmtPairs()
    {
        _fnmtDownloadPair.Items.Clear();
        (string From, string To)[] popular =
        [
            ("en", "zh-Hans"),
            ("zh-Hans", "en"),
            ("en", "zh-Hant"),
            ("ja", "en"),
            ("ko", "en"),
            ("fr", "en"),
            ("de", "en"),
            ("es", "en"),
            ("ru", "en"),
            ("en", "ja"),
            ("en", "ko"),
            ("en", "fr"),
            ("en", "de"),
            ("en", "es"),
            ("en", "ru"),
        ];

        foreach (var (from, to) in popular)
        {
            _fnmtDownloadPair.Items.Add(new ComboBoxItem
            {
                Content = $"{from} → {to}",
                Tag = (from, to),
            });
        }

        _fnmtDownloadPair.SelectedIndex = 0;
    }

    private void RefreshInstalledFirefoxNmtPacks()
    {
        if (_fnmtInstalledPacksPanel == null)
        {
            return;
        }

        _fnmtInstalledPacksPanel.Children.Clear();
        using var manager = new FirefoxNmt.Models.MozillaModelManager(
            EffectiveFirefoxNmtModelDir(),
            EffectiveFirefoxNmtConfigDir(),
            offline: true);
        var packs = manager.GetInstalledLanguagePacks();
        if (packs.Count == 0)
        {
            _fnmtInstalledPacksPanel.Children.Add(Hint(Properties.Resources.settings_fnmt_packs_none));
            return;
        }

        foreach (var pack in packs)
        {
            double mb = pack.SizeBytes / (1024.0 * 1024.0);
            string state = pack.IsOnnxReady
                ? Properties.Resources.settings_fnmt_packs_ready
                : Properties.Resources.settings_fnmt_packs_incomplete;

            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var del = SecondaryButton(Properties.Resources.settings_fnmt_packs_delete);
            del.Padding = new Thickness(8, 2, 8, 2);
            del.FontSize = 11.5;
            DockPanel.SetDock(del, Dock.Right);
            del.Click += (_, _) =>
            {
                try
                {
                    FirefoxNmtTranslatorCache.Unload();
                    using var mgr = new FirefoxNmt.Models.MozillaModelManager(
                        EffectiveFirefoxNmtModelDir(),
                        EffectiveFirefoxNmtConfigDir(),
                        offline: true);
                    mgr.RemoveLanguagePair(pack.FromLang, pack.ToLang);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Delete FirefoxNmt pack failed: {ex.Message}", typeof(SnipSettingsWindow));
                }

                RefreshInstalledFirefoxNmtPacks();
            };

            var label = new TextBlock
            {
                Text = string.Create(
                    System.Globalization.CultureInfo.CurrentCulture,
                    $"{pack.FromLang} → {pack.ToLang}   ({mb:F1} MB · {state})"),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
            };

            row.Children.Add(del);
            row.Children.Add(label);
            _fnmtInstalledPacksPanel.Children.Add(row);
        }
    }

    private async System.Threading.Tasks.Task RefreshFirefoxNmtRegistryAsync()
    {
        if (_fnmtRefreshPacksBtn == null || _fnmtPackStatus == null)
        {
            return;
        }

        _fnmtRefreshPacksBtn.IsEnabled = false;
        _fnmtDownloadBtn.IsEnabled = false;
        try
        {
            using var manager = new FirefoxNmt.Models.MozillaModelManager(
                EffectiveFirefoxNmtModelDir(),
                EffectiveFirefoxNmtConfigDir(),
                offline: false);
            await manager.RefreshRecordsAsync().ConfigureAwait(true);
            var pairs = await manager.GetAvailableLanguagePairsAsync().ConfigureAwait(true);

            _fnmtDownloadPair.Items.Clear();
            foreach (var (from, to) in pairs)
            {
                _fnmtDownloadPair.Items.Add(new ComboBoxItem
                {
                    Content = $"{from} → {to}",
                    Tag = (from, to),
                });
            }

            if (_fnmtDownloadPair.Items.Count > 0)
            {
                _fnmtDownloadPair.SelectedIndex = 0;
            }

            _fnmtPackStatus.Text = $"{pairs.Count} pairs loaded.";
        }
        catch (Exception ex)
        {
            _fnmtPackStatus.Text = ex.Message;
        }
        finally
        {
            _fnmtRefreshPacksBtn.IsEnabled = true;
            _fnmtDownloadBtn.IsEnabled = true;
        }
    }

    private async System.Threading.Tasks.Task DownloadSelectedFirefoxNmtPackAsync()
    {
        if (_fnmtDownloadPair?.SelectedItem is not ComboBoxItem item || item.Tag is not ValueTuple<string, string> pair)
        {
            return;
        }

        string pairLabel = $"{pair.Item1} → {pair.Item2}";
        _fnmtDownloadBtn.IsEnabled = false;
        _fnmtRefreshPacksBtn.IsEnabled = false;
        _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_downloading.Replace("{0}", pairLabel, StringComparison.Ordinal);

        try
        {
            string modelDir = EffectiveFirefoxNmtModelDir();
            string configDir = EffectiveFirefoxNmtConfigDir();
            await System.Threading.Tasks.Task.Run(async () =>
            {
                using var manager = new FirefoxNmt.Models.MozillaModelManager(modelDir, configDir, offline: false);
                await manager.EnsureModelAsync(pair.Item1, pair.Item2).ConfigureAwait(false);
            }).ConfigureAwait(true);

            _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_download_ok.Replace("{0}", pairLabel, StringComparison.Ordinal);
            RefreshInstalledFirefoxNmtPacks();
        }
        catch (Exception ex)
        {
            _fnmtPackStatus.Text = ex.Message;
        }
        finally
        {
            _fnmtDownloadBtn.IsEnabled = true;
            _fnmtRefreshPacksBtn.IsEnabled = true;
        }
    }
}
