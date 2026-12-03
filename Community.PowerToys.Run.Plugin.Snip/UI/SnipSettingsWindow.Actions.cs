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
    private void LoadDraftIntoUi()
    {
        SelectUiLanguage(_draft.UiLanguage);
        _saveDir.Text = _draft.SaveDirectory ?? string.Empty;
        _copyAfter.IsChecked = _draft.CopyAfterCapture;
        _autoSave.IsChecked = _draft.AutoSaveAfterCapture;
        _delayMs.Text = _draft.CaptureDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _scrollIntervalMs.Text = _draft.ScrollIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _scrollMaxTiles.Text = _draft.ScrollMaxTiles.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _hymtIdleUnload.Text = _draft.HyMtIdleUnloadMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var hotkey = _draft.GlobalHotkey ?? string.Empty;
        _hotkeyBox.Text = hotkey;
        _hotkeyStatus.Text = string.IsNullOrWhiteSpace(hotkey)
            ? Properties.Resources.settings_hotkey_disabled
            : Properties.Resources.settings_hotkey_current.Replace("{0}", hotkey, StringComparison.Ordinal);

        SelectOcrEngine(_draft.OcrEngine);
        SelectOcrBackend(_draft.OcrBackend);
        _prewarmOcr.IsChecked = _draft.PrewarmOcrOnCapture;
        SelectWindowsOcrLanguage(_draft.WindowsOcrLanguage);
        SelectProvider(_draft.TranslatorProvider);
        _bilibiliModel.Text = string.IsNullOrWhiteSpace(_draft.BilibiliModel)
            ? TranslatorFactory.DefaultBilibiliModel
            : _draft.BilibiliModel;
        _directImageTranslate.IsChecked = _draft.DirectImageTranslate;
        _targetLang.Text = _draft.TargetLanguage ?? string.Empty;
        _translationCache.IsChecked = _draft.TranslationCacheEnabled;
        _prewarmTranslator.IsChecked = _draft.PrewarmTranslatorOnTranslate;
        _localApiEnabled.IsChecked = _draft.LocalApiEnabled;
        _localApiPort.Text = _draft.LocalApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _localApiToken.Text = _draft.LocalApiToken ?? string.Empty;
        _localApiOrigins.Text = _draft.LocalApiAllowedOrigins ?? string.Empty;
        UpdateLocalApiStatus();
        UpdateTranslationCacheStatus(cleared: false);
        _httpUrl.Text = _draft.HttpBaseUrl ?? string.Empty;
        var key = _draft.HttpApiKey ?? string.Empty;
        _httpKeyPassword.Password = key;
        _httpKeyPlain.Text = key;
        _httpKeyShow.IsChecked = false;
        _httpKeyPassword.Visibility = Visibility.Visible;
        _httpKeyPlain.Visibility = Visibility.Collapsed;
        _httpModel.Text = _draft.HttpModel ?? string.Empty;
        _hymtPath.Text = _draft.HyMtGgufPath ?? string.Empty;
        _hymtCustomUrl.Text = _draft.HyMtCustomDownloadUrl ?? string.Empty;
        SelectBackend(_draft.HyMtBackend);
    }

    private void OnSave()
    {
        if (!int.TryParse(_delayMs.Text?.Trim(), out var delay) || delay < 0)
        {
            delay = 150;
        }

        delay = Math.Min(2000, delay);

        var hotkeyText = (_hotkeyBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(hotkeyText)
            && !HotkeyParser.TryParse(hotkeyText, out _, out _, out var parseError))
        {
            MessageBox.Show(
                parseError ?? Properties.Resources.settings_hotkey_invalid,
                Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        CaptureDraftFromUi(delay, hotkeyText);

        if (!SnipSettingsPersister.Persist(SnipSettingsPersister.BuildPatchesFromSettings(_draft)))
        {
            MessageBox.Show(this, Properties.Resources.settings_save_failed, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _target.CopyFrom(_draft);
        UiLanguageHelper.Apply(_target.UiLanguage);
        LocalTranslationApi.Apply(_target);
        UpdateLocalApiStatus();

        DialogResult = true;
        Close();
    }

    private void CaptureDraftFromUi(int delay, string hotkeyText)
    {
        _draft.SaveDirectory = _saveDir.Text?.Trim() ?? string.Empty;
        _draft.CopyAfterCapture = _copyAfter.IsChecked == true;
        _draft.AutoSaveAfterCapture = _autoSave.IsChecked == true;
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
        if (!int.TryParse(_hymtIdleUnload.Text?.Trim(), out var idleUnload))
        {
            idleUnload = _draft.HyMtIdleUnloadMinutes;
        }

        _draft.HyMtIdleUnloadMinutes = Math.Clamp(idleUnload, 0, HyMT2SharpTranslatorCache.MaxIdleUnloadMinutes);
        _draft.GlobalHotkey = HotkeyParser.Normalize(hotkeyText);
        _draft.OcrEngine = SelectedOcrEngine();
        _draft.OcrBackend = SelectedOcrBackend();
        _draft.PrewarmOcrOnCapture = _prewarmOcr.IsChecked == true;
        _draft.WindowsOcrLanguage = SelectedWindowsOcrLanguage();
        _draft.TranslatorProvider = SelectedProvider();
        _draft.BilibiliModel = string.IsNullOrWhiteSpace(_bilibiliModel.Text)
            ? TranslatorFactory.DefaultBilibiliModel
            : _bilibiliModel.Text.Trim();
        _draft.DirectImageTranslate = _directImageTranslate.IsChecked == true;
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
        _draft.HttpBaseUrl = _httpUrl.Text?.Trim() ?? string.Empty;
        _draft.HttpApiKey = GetHttpApiKeyFromUi();
        _draft.HttpModel = _httpModel.Text?.Trim() ?? string.Empty;
        _draft.HyMtGgufPath = _hymtPath.Text?.Trim() ?? string.Empty;
        _draft.HyMtCustomDownloadUrl = _hymtCustomUrl.Text?.Trim() ?? string.Empty;
        _draft.HyMtBackend = SelectedBackend();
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
        CaptureDraftFromUi(delay, (_hotkeyBox.Text ?? string.Empty).Trim());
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

    private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HotkeyParser.IsModifierKey(key))
        {
            e.Handled = true;
            return;
        }

        if (key == Key.Escape)
        {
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

        var display = HotkeyParser.Format(mods, key);
        _hotkeyBox.Text = display;
        _hotkeyStatus.Text = Properties.Resources.settings_hotkey_current.Replace("{0}", display, StringComparison.Ordinal);
        _hotkeyStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        e.Handled = true;
    }

    private void UpdateTranslateVisibility()
    {
        var provider = SelectedProvider();
        _bilibiliPanel.Visibility = provider == TranslatorProvider.BilibiliIndex
            ? Visibility.Visible
            : Visibility.Collapsed;
        _httpPanel.Visibility = provider == TranslatorProvider.HttpOpenAi
            ? Visibility.Visible
            : Visibility.Collapsed;
        _hymtPanel.Visibility = provider == TranslatorProvider.HyMT2Sharp
            ? Visibility.Visible
            : Visibility.Collapsed;
        _directImageTranslate.IsEnabled = provider is TranslatorProvider.BilibiliIndex or TranslatorProvider.HttpOpenAi;
    }

    private void OnHttpKeyShowToggled(object sender, RoutedEventArgs e)
    {
        bool show = _httpKeyShow.IsChecked == true;
        if (show)
        {
            _httpKeyPlain.Text = _httpKeyPassword.Password ?? string.Empty;
            _httpKeyPassword.Visibility = Visibility.Collapsed;
            _httpKeyPlain.Visibility = Visibility.Visible;
            _httpKeyShow.Content = Properties.Resources.settings_http_key_hide;
        }
        else
        {
            _httpKeyPassword.Password = _httpKeyPlain.Text ?? string.Empty;
            _httpKeyPlain.Visibility = Visibility.Collapsed;
            _httpKeyPassword.Visibility = Visibility.Visible;
            _httpKeyShow.Content = Properties.Resources.settings_http_key_show;
        }
    }

    private string GetHttpApiKeyFromUi()
    {
        if (_httpKeyShow?.IsChecked == true)
        {
            return _httpKeyPlain?.Text?.Trim() ?? string.Empty;
        }

        return _httpKeyPassword?.Password?.Trim() ?? string.Empty;
    }

    private void SelectWindowsOcrLanguage(string tag)
    {
        var want = string.IsNullOrWhiteSpace(tag) ? "auto" : tag.Trim();
        for (int i = 0; i < _windowsOcrLang.Items.Count; i++)
        {
            if (_windowsOcrLang.Items[i] is ComboBoxItem item
                && item.Tag is string t
                && t.Equals(want, StringComparison.OrdinalIgnoreCase))
            {
                _windowsOcrLang.SelectedIndex = i;
                return;
            }
        }

        // Saved tag not installed anymore — keep Auto, but surface the raw tag as an extra item.
        if (!want.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            _windowsOcrLang.Items.Add(new ComboBoxItem { Content = want + " (?)", Tag = want });
            _windowsOcrLang.SelectedIndex = _windowsOcrLang.Items.Count - 1;
            return;
        }

        _windowsOcrLang.SelectedIndex = 0;
    }

    private string SelectedWindowsOcrLanguage()
        => _windowsOcrLang?.SelectedItem is ComboBoxItem item && item.Tag is string t && !string.IsNullOrWhiteSpace(t)
            ? t
            : "auto";

    private void SelectOcrEngine(OcrEngineKind engine)
    {
        _ocrEngine.SelectedIndex = 0;
        for (var i = 0; i < _ocrEngine.Items.Count; i++)
        {
            if (_ocrEngine.Items[i] is ComboBoxItem item && item.Tag is OcrEngineKind k && k == engine)
            {
                _ocrEngine.SelectedIndex = i;
                return;
            }
        }
    }

    private OcrEngineKind SelectedOcrEngine()
        => _ocrEngine?.SelectedItem is ComboBoxItem item && item.Tag is OcrEngineKind k ? k : OcrEngineKind.Auto;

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

    private void SelectBackend(HyMtBackendKind backend)
    {
        for (var i = 0; i < _hymtBackend.Items.Count; i++)
        {
            if (_hymtBackend.Items[i] is ComboBoxItem item && item.Tag is HyMtBackendKind b && b == backend)
            {
                _hymtBackend.SelectedIndex = i;
                return;
            }
        }

        _hymtBackend.SelectedIndex = 0;
    }

    private HyMtBackendKind SelectedBackend()
    {
        if (_hymtBackend.SelectedItem is ComboBoxItem item && item.Tag is HyMtBackendKind b)
        {
            return b;
        }

        return HyMtBackendKind.Auto;
    }

    private void BrowseGguf()
    {
        var dialog = new OpenFileDialog
        {
            Title = Properties.Resources.opt_tr_hymt_path_label,
            Filter = "GGUF (*.gguf)|*.gguf|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrWhiteSpace(_hymtPath.Text))
        {
            try
            {
                dialog.InitialDirectory = Path.GetDirectoryName(_hymtPath.Text);
                dialog.FileName = Path.GetFileName(_hymtPath.Text);
            }
            catch (ArgumentException)
            {
                // Malformed path text: dialog just opens without an initial dir.
            }
        }

        if (dialog.ShowDialog(this) == true)
        {
            _hymtPath.Text = dialog.FileName;
        }
    }

    private void DownloadRecommended()
    {
        var custom = _hymtCustomUrl.Text?.Trim() ?? string.Empty;
        var (ok, path, error) = HyMtModelDownloadDialog.ShowDialogAndDownload(
            customDownloadUrl: custom,
            owner: this);
        if (ok && !string.IsNullOrWhiteSpace(path))
        {
            _hymtPath.Text = path;
            MessageBox.Show(
                $"{Properties.Resources.tr_download_settings_ok} {path}",
                Properties.Resources.tr_download_title,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            MessageBox.Show(
                error,
                Properties.Resources.tr_download_title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
