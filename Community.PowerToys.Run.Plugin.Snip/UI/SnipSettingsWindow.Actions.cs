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
    private readonly List<string> _numberAdjustments = [];

    private void LoadDraftIntoUi()
    {
        SelectUiLanguage(_draft.UiLanguage);
        _saveDir.Text = _draft.SaveDirectory ?? string.Empty;
        _fileNameTemplate.Text = _draft.FileNameTemplate ?? string.Empty;
        _jpegQuality.Text = _draft.JpegQuality.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SelectDefaultSaveFormat(_draft.DefaultSaveFormat);
        _openFolderAfterSave.IsChecked = _draft.OpenFolderAfterSave;
        _gifIntervalMs.Text = _draft.GifFrameIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _gifMaxDimension.Text = _draft.GifMaxDimension.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _gifMaxFrames.Text = _draft.GifMaxFrames.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateFileNamePreview();
        _textBackground.IsChecked = _draft.TextBackgroundEnabled;
        _textBackgroundColor.Text = _draft.TextBackgroundColorHex ?? "#000000";
        _textBackgroundOpacity.Text = _draft.TextBackgroundOpacityPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautify.IsChecked = _draft.BeautifyEnabled;
        _beautifyPadding.Text = _draft.BeautifyPadding.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautifyRadius.Text = _draft.BeautifyCornerRadius.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _beautifyShadow.IsChecked = _draft.BeautifyShadow;
        _beautifyShadowIntensity.Text = _draft.BeautifyShadowIntensity.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SelectBeautifyBackgroundPreset(_draft.BeautifyBackgroundPreset);
        _beautifyBackground.Text = _draft.BeautifyBackgroundColorHex ?? string.Empty;
        UpdateBeautifyPreview();
        _copyAfter.IsChecked = _draft.CopyAfterCapture;
        _notifyOnCopy.IsChecked = _draft.NotifyOnCopy;
        _checkForUpdates.IsChecked = _draft.CheckForUpdates;
        _verboseScrollLogging.IsChecked = _draft.VerboseScrollLogging;
        _autoSave.IsChecked = _draft.AutoSaveAfterCapture;
        _historyEnabled.IsChecked = _draft.HistoryEnabled;
        _historyRetentionDays.Text = _draft.HistoryRetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
            TokenText = _draft.LocalApiToken ?? string.Empty;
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

        string name = ScreenshotFileSaver.BuildFileName(_fileNameTemplate.Text, 1920, 1080, PngEncoder.ExtensionFor(SelectedDefaultSaveFormat()));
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

        // Publish a fresh instance wholesale; the previously applied
        // snapshot is never mutated. Hidden editor-owned options keep the
        // latest known values (Main re-takes them from its current
        // snapshot too, covering picks made after this window opened).
        var applied = _draft.Clone();
        applied.RecentColors = _target.RecentColors;
        applied.LastSelection = _target.LastSelection;
        _target = applied;
        UiLanguageHelper.Apply(applied.UiLanguage);

        // Guarded: saving from a window that outlived plugin Dispose must
        // not resurrect the local API past teardown.
        LocalTranslationApi.TryApplyUnlessStopped(applied);
        UpdateLocalApiStatus();

        // Apply must take effect now (hotkey registration, idle unload,
        // verbose logging, update check), not only when the dialog later
        // closes with Save: Apply-then-Cancel previously persisted the
        // settings while the running plugin kept the old hotkeys.
        try
        {
            _onApplied?.Invoke(applied);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings onApplied failed: {ex.Message}", ex, typeof(SnipSettingsWindow));
        }

        if (_numberAdjustments.Count > 0)
        {
            string adjusted = Properties.Resources.settings_number_adjusted
                .Replace("{0}", string.Join(", ", _numberAdjustments), StringComparison.Ordinal);
            if (!closeWindow && _footerStatus != null)
            {
                _footerStatus.Text = Properties.Resources.settings_applied + " " + adjusted;
                return;
            }

            MessageBox.Show(this, adjusted, Title, MessageBoxButton.OK, MessageBoxImage.Information);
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

    // Reads a numeric box, clamping to [min, max]; when the typed value was
    // out of range or unparseable, the box is rewritten with the value that
    // will actually be saved and the field is recorded so OnSave can tell
    // the user instead of silently changing their input.
    private int ReadNumber(TextBox box, string label, int min, int max, int fallback)
    {
        int value = int.TryParse(box.Text?.Trim(), out int parsed) ? Math.Clamp(parsed, min, max) : fallback;
        string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(box.Text?.Trim(), text, StringComparison.Ordinal))
        {
            _numberAdjustments.Add($"{label} \u2192 {text} ({min}\u2013{max})");
            box.Text = text;
        }

        return value;
    }

    private void CaptureDraftFromUi(int delay)
    {
        _numberAdjustments.Clear();
        _draft.SaveDirectory = _saveDir.Text?.Trim() ?? string.Empty;
        _draft.FileNameTemplate = _fileNameTemplate.Text?.Trim() ?? string.Empty;
        _draft.JpegQuality = ReadNumber(_jpegQuality, Properties.Resources.opt_jpeg_quality_label, 1, 100, _draft.JpegQuality);
        _draft.DefaultSaveFormat = SelectedDefaultSaveFormat();
        _draft.OpenFolderAfterSave = _openFolderAfterSave.IsChecked == true;
        _draft.GifFrameIntervalMs = ReadNumber(_gifIntervalMs, Properties.Resources.opt_gif_interval_label, 20, 1000, _draft.GifFrameIntervalMs);
        _draft.GifMaxDimension = ReadNumber(_gifMaxDimension, Properties.Resources.opt_gif_max_dimension_label, 240, 2560, _draft.GifMaxDimension);
        _draft.GifMaxFrames = ReadNumber(_gifMaxFrames, Properties.Resources.opt_gif_max_frames_label, 10, 600, _draft.GifMaxFrames);
        _draft.TextBackgroundEnabled = _textBackground.IsChecked == true;
        _draft.TextBackgroundColorHex = string.IsNullOrWhiteSpace(_textBackgroundColor.Text)
            ? "#000000"
            : _textBackgroundColor.Text.Trim();
        _draft.TextBackgroundOpacityPercent = ReadNumber(_textBackgroundOpacity, Properties.Resources.opt_text_bg_opacity_label, 0, 100, _draft.TextBackgroundOpacityPercent);
        _draft.BeautifyEnabled = _beautify.IsChecked == true;
        _draft.BeautifyPadding = ReadNumber(_beautifyPadding, Properties.Resources.opt_beautify_padding_label, 0, 256, _draft.BeautifyPadding);
        _draft.BeautifyCornerRadius = ReadNumber(_beautifyRadius, Properties.Resources.opt_beautify_radius_label, 0, 64, _draft.BeautifyCornerRadius);
        _draft.BeautifyShadow = _beautifyShadow.IsChecked == true;
        _draft.BeautifyShadowIntensity = ReadNumber(_beautifyShadowIntensity, Properties.Resources.opt_beautify_shadow_intensity_label, 0, 100, _draft.BeautifyShadowIntensity);
        _draft.BeautifyBackgroundPreset = SelectedBeautifyBackgroundPreset();
        _draft.BeautifyBackgroundColorHex = _beautifyBackground.Text?.Trim() ?? string.Empty;
        _draft.CopyAfterCapture = _copyAfter.IsChecked == true;
        _draft.NotifyOnCopy = _notifyOnCopy.IsChecked == true;
        _draft.CheckForUpdates = _checkForUpdates.IsChecked == true;
        _draft.VerboseScrollLogging = _verboseScrollLogging.IsChecked == true;
        _draft.AutoSaveAfterCapture = _autoSave.IsChecked == true;
        _draft.HistoryEnabled = _historyEnabled.IsChecked == true;
        _draft.HistoryRetentionDays = ReadNumber(_historyRetentionDays, Properties.Resources.opt_history_retention_label, 0, 3650, _draft.HistoryRetentionDays);
        _draft.CaptureDelayMs = delay;
        _draft.ScrollIntervalMs = ReadNumber(_scrollIntervalMs, Properties.Resources.opt_scroll_interval_label, 50, 1000, _draft.ScrollIntervalMs);
        _draft.ScrollMaxTiles = ReadNumber(_scrollMaxTiles, Properties.Resources.opt_scroll_maxtiles_label, 10, 500, _draft.ScrollMaxTiles);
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
        _draft.LocalApiPort = ReadNumber(_localApiPort, Properties.Resources.opt_local_api_port_label, 1024, 65535, _draft.LocalApiPort);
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
        var uiLang = SelectedUiLanguage();
        _draft.UiLanguage = uiLang == UiLanguageHelper.System ? string.Empty : uiLang;
        _draft.FirefoxNmtModelDir = _fnmtModelDir.Text?.Trim() ?? string.Empty;
        _draft.FirefoxNmtSourceLanguage = SelectedFirefoxNmtSourceLanguage();
        _draft.FirefoxNmtOfflineMode = _fnmtOfflineMode.IsChecked == true;
        _draft.FirefoxNmtIdleUnloadMinutes = ReadNumber(_fnmtIdleUnload, Properties.Resources.opt_tr_fnmt_idle_label, 0, FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes, _draft.FirefoxNmtIdleUnloadMinutes);
    }

    private void SelectBeautifyBackgroundPreset(BeautifyBackgroundPreset preset)
    {
        if (_beautifyBackgroundPreset == null)
        {
            return;
        }

        for (int i = 0; i < _beautifyBackgroundPreset.Items.Count; i++)
        {
            if (_beautifyBackgroundPreset.Items[i] is ComboBoxItem item
                && item.Tag is BeautifyBackgroundPreset tag
                && tag == preset)
            {
                _beautifyBackgroundPreset.SelectedIndex = i;
                return;
            }
        }

        _beautifyBackgroundPreset.SelectedIndex = 0;
    }

    private BeautifyBackgroundPreset SelectedBeautifyBackgroundPreset()
        => _beautifyBackgroundPreset?.SelectedItem is ComboBoxItem item && item.Tag is BeautifyBackgroundPreset preset
            ? preset
            : BeautifyBackgroundPreset.Solid;

    private void UpdateBeautifyPreview()
    {
        if (_beautifyPreviewOuter == null || _beautifyPreviewInner == null || _beautifyPreviewShadow == null)
        {
            return;
        }

        var preset = SelectedBeautifyBackgroundPreset();
        int padding = int.TryParse(_beautifyPadding?.Text?.Trim(), out int p) ? Math.Clamp(p, 0, 256) : 32;
        int radius = int.TryParse(_beautifyRadius?.Text?.Trim(), out int r) ? Math.Clamp(r, 0, 64) : 12;
        int intensity = int.TryParse(_beautifyShadowIntensity?.Text?.Trim(), out int si) ? Math.Clamp(si, 0, 100) : 50;
        bool shadowOn = _beautifyShadow?.IsChecked == true && intensity > 0;
        string bgHex = _beautifyBackground?.Text?.Trim() ?? string.Empty;

        var options = new BeautifyOptions
        {
            Padding = padding,
            CornerRadius = radius,
            Shadow = shadowOn,
            ShadowIntensity = intensity,
            BackgroundPreset = preset,
            Background = string.IsNullOrWhiteSpace(bgHex)
                ? null
                : SnipSettings.ParseColorHexOrDefault(bgHex, Colors.White),
        };

        var brush = ExportBeautifier.CreateBackgroundBrush(options);
        _beautifyPreviewOuter.Background = brush ?? Brushes.Transparent;
        _beautifyPreviewOuter.Padding = new Thickness(Math.Clamp(padding * 0.45, 4, 36));
        _beautifyPreviewInner.CornerRadius = new CornerRadius(Math.Clamp(radius * 0.75, 0, 28));
        _beautifyPreviewShadow.Opacity = shadowOn ? (intensity / 100.0) * 0.7 : 0;
        _beautifyPreviewShadow.BlurRadius = shadowOn ? Math.Clamp(4 + (intensity * 0.22), 4, 28) : 0;
        if (_beautifyBackground != null)
        {
            _beautifyBackground.IsEnabled = preset == BeautifyBackgroundPreset.Solid;
        }
    }

    private void SelectDefaultSaveFormat(ImageFileFormat format)
    {
        for (int i = 0; i < _defaultSaveFormat.Items.Count; i++)
        {
            if (_defaultSaveFormat.Items[i] is ComboBoxItem item
                && item.Tag is ImageFileFormat tag
                && tag == format)
            {
                _defaultSaveFormat.SelectedIndex = i;
                return;
            }
        }

        _defaultSaveFormat.SelectedIndex = 0;
    }

    private ImageFileFormat SelectedDefaultSaveFormat()
        => _defaultSaveFormat?.SelectedItem is ComboBoxItem item && item.Tag is ImageFileFormat format
            ? format
            : ImageFileFormat.Png;

    /// <summary>
    /// Restores the draft to factory defaults (hidden editor-owned options
    /// and the UI language are kept so the window does not flip language
    /// mid-edit). Nothing is persisted or applied until Apply/Save, except
    /// the local-API live preview, which follows the draft as usual and
    /// reverts on Cancel.
    /// </summary>
    private void OnResetDefaults()
    {
        var confirm = MessageBox.Show(
            this,
            Properties.Resources.settings_reset_defaults_confirm,
            Title,
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        var defaults = new SnipSettings();
        string recentColors = _draft.RecentColors;
        string lastSelection = _draft.LastSelection;
        string uiLanguage = _draft.UiLanguage;

        // Keep the local-API token (and its undecryptable-stored-value
        // guard): resetting preferences must not silently rotate the
        // credential every configured client uses, nor overwrite a
        // stored ciphertext this machine cannot decrypt with an empty
        // token. The API itself resets to disabled like everything else.
        string localApiToken = _draft.LocalApiToken;
        bool localApiTokenUndecryptable = _draft.LocalApiTokenUndecryptable;
        _draft.CopyFrom(defaults);
        _draft.RecentColors = recentColors;
        _draft.LastSelection = lastSelection;
        _draft.UiLanguage = uiLanguage;
        _draft.LocalApiToken = localApiToken;
        _draft.LocalApiTokenUndecryptable = localApiTokenUndecryptable;
        if (_searchBox != null)
        {
            // Show the reset values: a leftover search filter would keep
            // most cards hidden behind the "defaults restored" status.
            _searchBox.Text = string.Empty;
        }

        SetTokenVisible(false);
        LoadDraftIntoUi();
        UpdateTranslateVisibility();
        LocalTranslationApi.TryApplyUnlessStopped(_draft);
        if (_footerStatus != null)
        {
            _footerStatus.Text = Properties.Resources.settings_reset_defaults_done;
        }
    }

    private void BrowseSaveDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Properties.Resources.opt_save_dir_label,
        };
        string current = ScreenshotFileSaver.ResolveDirectory(
            _saveDir.Text?.Trim() ?? string.Empty,
            SnipSettings.DefaultSaveFolder);
        if (Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _saveDir.Text = dialog.FolderName;
        }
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
            _hotkeyStatus.Foreground = _theme.ErrorText;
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
        var mods = HotkeyParser.ModifiersFromKeyboard();
        if (HotkeyParser.IsModifierKey(key))
        {
            e.Handled = true;
            return;
        }

        // Plain Tab / Shift+Tab move focus as usual (keyboard users must be
        // able to leave the box); with Ctrl/Alt/Win it binds like any key.
        bool shiftOnly = mods == HotkeyParser.ModShift;
        if (key == Key.Tab && (mods == 0 || shiftOnly))
        {
            return;
        }

        // Plain Escape leaves the box; modified Escape binds.
        if (key == Key.Escape && mods == 0)
        {
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            e.Handled = true;
            return;
        }

        // Plain Back/Delete clears; modified Back/Delete binds (the parser
        // has always accepted these from a hand-edited settings.json).
        if (key is Key.Back or Key.Delete && mods == 0)
        {
            box.Text = string.Empty;
            UpdateHotkeyStatus();
            e.Handled = true;
            return;
        }

        if (mods == 0)
        {
            _hotkeyStatus.Text = Properties.Resources.settings_hotkey_need_modifier;
            _hotkeyStatus.Foreground = _theme.ErrorText;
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
        bool visible = provider == TranslatorProvider.FirefoxNmt;

        // Respect an active settings search as well: switching provider
        // (or clearing the search) must not resurrect the panel on a
        // page the filter has narrowed away from it.
        if (visible && _settingsSearchNeedle.Length > 0)
        {
            visible = CollectSearchText(_firefoxNmtPanel)
                .Contains(_settingsSearchNeedle, StringComparison.OrdinalIgnoreCase);
        }

        _firefoxNmtPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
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
            del.Click += (_, _) => SafeFireAndForget.Run(
                () => DeleteFirefoxNmtPackAsync(pack.FromLang, pack.ToLang, mb, del),
                "SnipSettingsWindow.DeleteFirefoxNmtPackAsync",
                typeof(SnipSettingsWindow));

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

    private async System.Threading.Tasks.Task DeleteFirefoxNmtPackAsync(string fromLang, string toLang, double mb, Button del)
    {
        string pairLabel = $"{fromLang} \u2192 {toLang}";
        var confirm = MessageBox.Show(
            this,
            string.Create(
                System.Globalization.CultureInfo.CurrentCulture,
                $"{Properties.Resources.settings_fnmt_packs_delete_confirm.Replace("{0}", pairLabel, StringComparison.Ordinal).Replace("{1:F1}", mb.ToString("F1", System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)}"),
            Title,
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        del.IsEnabled = false;
        string modelDir = EffectiveFirefoxNmtModelDir();
        string configDir = EffectiveFirefoxNmtConfigDir();
        bool removed = false;
        try
        {
            // Recursive delete + size enumeration stay off the UI
            // thread; a large pack must not freeze the settings window.
            removed = await System.Threading.Tasks.Task.Run(() =>
            {
                FirefoxNmtTranslatorCache.Unload();
                using var mgr = new FirefoxNmt.Models.MozillaModelManager(modelDir, configDir, offline: true);
                return mgr.RemoveLanguagePair(fromLang, toLang);
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Delete FirefoxNmt pack failed: {ex.Message}", typeof(SnipSettingsWindow));
        }

        if (!IsLoaded)
        {
            return;
        }

        RefreshInstalledFirefoxNmtPacks();
        if (!removed && _fnmtPackStatus != null)
        {
            _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_delete_failed
                .Replace("{0}", pairLabel, StringComparison.Ordinal);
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
        using var cts = new System.Threading.CancellationTokenSource();
        _modelDownloadCts = cts;
        try
        {
            using var manager = new FirefoxNmt.Models.MozillaModelManager(
                EffectiveFirefoxNmtModelDir(),
                EffectiveFirefoxNmtConfigDir(),
                offline: false);
            await manager.RefreshRecordsAsync(cts.Token).ConfigureAwait(true);
            var pairs = await manager.GetAvailableLanguagePairsAsync(cts.Token).ConfigureAwait(true);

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

            _fnmtPackStatus.Text = string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{Properties.Resources.settings_pairs_loaded.Replace("{0}", pairs.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)}");
        }
        catch (OperationCanceledException)
        {
            // Window closed mid-refresh; nothing to report.
        }
        catch (Exception ex)
        {
            _fnmtPackStatus.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_modelDownloadCts, cts))
            {
                _modelDownloadCts = null;
            }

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
        _fnmtRefreshPacksBtn.IsEnabled = false;
        _fnmtDownloadBtn.Content = Properties.Resources.settings_fnmt_packs_cancel_download;
        _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_downloading.Replace("{0}", pairLabel, StringComparison.Ordinal);

        using var cts = new System.Threading.CancellationTokenSource();
        _modelDownloadCts = cts;
        try
        {
            string modelDir = EffectiveFirefoxNmtModelDir();
            string configDir = EffectiveFirefoxNmtConfigDir();
            await System.Threading.Tasks.Task.Run(async () =>
            {
                using var manager = new FirefoxNmt.Models.MozillaModelManager(modelDir, configDir, offline: false);
                await manager.EnsureModelAsync(pair.Item1, pair.Item2, cts.Token).ConfigureAwait(false);
            }).ConfigureAwait(true);

            _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_download_ok.Replace("{0}", pairLabel, StringComparison.Ordinal);
            RefreshInstalledFirefoxNmtPacks();
        }
        catch (OperationCanceledException)
        {
            _fnmtPackStatus.Text = Properties.Resources.settings_fnmt_packs_download_cancelled.Replace("{0}", pairLabel, StringComparison.Ordinal);
            RefreshInstalledFirefoxNmtPacks();
        }
        catch (Exception ex)
        {
            _fnmtPackStatus.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_modelDownloadCts, cts))
            {
                _modelDownloadCts = null;
            }

            _fnmtDownloadBtn.Content = Properties.Resources.settings_fnmt_packs_download;
            _fnmtDownloadBtn.IsEnabled = true;
            _fnmtRefreshPacksBtn.IsEnabled = true;
        }
    }
}
