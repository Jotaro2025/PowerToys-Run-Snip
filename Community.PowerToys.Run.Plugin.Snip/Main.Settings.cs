// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.PowerToys.Settings.UI.Library;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip;

public partial class Main
{
    // Option keys are persisted in PowerToys settings; keep them stable.
    private const string OptionSaveDirectory = "SaveDirectory";
    private const string OptionCopyAfterCapture = "CopyAfterCapture";
    private const string OptionNotifyOnCopy = "NotifyOnCopy";
    private const string OptionAutoSaveAfterCapture = "AutoSaveAfterCapture";
    private const string OptionFileNameTemplate = "FileNameTemplate";
    private const string OptionJpegQuality = "JpegQuality";
    private const string OptionTextBackgroundEnabled = "TextBackgroundEnabled";
    private const string OptionTextBackgroundColorHex = "TextBackgroundColorHex";
    private const string OptionTextBackgroundOpacityPercent = "TextBackgroundOpacityPercent";
    private const string OptionBeautifyEnabled = "BeautifyEnabled";
    private const string OptionBeautifyPadding = "BeautifyPadding";
    private const string OptionBeautifyCornerRadius = "BeautifyCornerRadius";
    private const string OptionBeautifyShadow = "BeautifyShadow";
    private const string OptionBeautifyBackgroundColorHex = "BeautifyBackgroundColorHex";
    private const string OptionHistoryEnabled = "HistoryEnabled";
    private const string OptionCaptureDelayMs = "CaptureDelayMs";
    private const string OptionScrollIntervalMs = "ScrollIntervalMs";
    private const string OptionScrollMaxTiles = "ScrollMaxTiles";
    private const string OptionTranslatorProvider = "TranslatorProvider";
    private const string OptionOcrBackend = "OcrBackend";
    private const string OptionPrewarmOcrOnCapture = "PrewarmOcrOnCapture";
    private const string OptionTargetLanguage = "TargetLanguage";
    private const string OptionTranslationCacheEnabled = "TranslationCacheEnabled";
    private const string OptionPrewarmTranslatorOnTranslate = "PrewarmTranslatorOnTranslate";
    private const string OptionLocalApiEnabled = "LocalApiEnabled";
    private const string OptionLocalApiPort = "LocalApiPort";
    private const string OptionLocalApiToken = "LocalApiToken";
    private const string OptionLocalApiAllowedOrigins = "LocalApiAllowedOrigins";
    private const string OptionUiLanguage = "UiLanguage";
    private const string OptionFirefoxNmtModelDir = "FirefoxNmtModelDir";
    private const string OptionFirefoxNmtSourceLanguage = "FirefoxNmtSourceLanguage";
    private const string OptionFirefoxNmtOfflineMode = "FirefoxNmtOfflineMode";
    private const string OptionFirefoxNmtIdleUnloadMinutes = "FirefoxNmtIdleUnloadMinutes";
    private const string OptionUnloadFirefoxNmt = "UnloadFirefoxNmtModel";
    private const string OptionCheckForUpdates = "CheckForUpdates";
    private const string OptionVerboseScrollLogging = "VerboseScrollLogging";

    public IEnumerable<PluginAdditionalOption> AdditionalOptions => new List<PluginAdditionalOption>()
    {
        new PluginAdditionalOption()
        {
            Key = OptionSaveDirectory,
            DisplayLabel = Properties.Resources.opt_save_dir_label,
            DisplayDescription = Properties.Resources.opt_save_dir_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.SaveDirectory,
            PlaceholderText = SnipSettings.DefaultSaveFolder,
        },
        new PluginAdditionalOption()
        {
            Key = OptionCopyAfterCapture,
            DisplayLabel = Properties.Resources.opt_copy_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.CopyAfterCapture,
        },
        new PluginAdditionalOption()
        {
            Key = OptionNotifyOnCopy,
            DisplayLabel = Properties.Resources.opt_notify_copy_label,
            DisplayDescription = Properties.Resources.opt_notify_copy_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.NotifyOnCopy,
        },
        new PluginAdditionalOption()
        {
            Key = OptionAutoSaveAfterCapture,
            DisplayLabel = Properties.Resources.opt_autosave_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.AutoSaveAfterCapture,
        },
        new PluginAdditionalOption()
        {
            Key = OptionFileNameTemplate,
            DisplayLabel = Properties.Resources.opt_filename_template_label,
            DisplayDescription = Properties.Resources.opt_filename_template_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.FileNameTemplate,
            PlaceholderText = Services.FileNameTemplate.DefaultTemplate,
        },
        new PluginAdditionalOption()
        {
            Key = OptionJpegQuality,
            DisplayLabel = Properties.Resources.opt_jpeg_quality_label,
            DisplayDescription = Properties.Resources.opt_jpeg_quality_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.JpegQuality,
            NumberBoxMin = 1,
            NumberBoxMax = 100,
            NumberBoxSmallChange = 1,
            NumberBoxLargeChange = 10,
        },
        new PluginAdditionalOption()
        {
            Key = OptionTextBackgroundEnabled,
            DisplayLabel = Properties.Resources.opt_text_bg_label,
            DisplayDescription = Properties.Resources.opt_text_bg_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.TextBackgroundEnabled,
        },
        new PluginAdditionalOption()
        {
            Key = OptionTextBackgroundColorHex,
            DisplayLabel = Properties.Resources.opt_text_bg_color_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.TextBackgroundColorHex,
            PlaceholderText = "#000000",
        },
        new PluginAdditionalOption()
        {
            Key = OptionTextBackgroundOpacityPercent,
            DisplayLabel = Properties.Resources.opt_text_bg_opacity_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.TextBackgroundOpacityPercent,
            NumberBoxMin = 0,
            NumberBoxMax = 100,
            NumberBoxSmallChange = 5,
            NumberBoxLargeChange = 10,
        },
        new PluginAdditionalOption()
        {
            Key = OptionBeautifyEnabled,
            DisplayLabel = Properties.Resources.opt_beautify_label,
            DisplayDescription = Properties.Resources.opt_beautify_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.BeautifyEnabled,
        },
        new PluginAdditionalOption()
        {
            Key = OptionBeautifyPadding,
            DisplayLabel = Properties.Resources.opt_beautify_padding_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.BeautifyPadding,
            NumberBoxMin = 0,
            NumberBoxMax = 256,
            NumberBoxSmallChange = 4,
            NumberBoxLargeChange = 16,
        },
        new PluginAdditionalOption()
        {
            Key = OptionBeautifyCornerRadius,
            DisplayLabel = Properties.Resources.opt_beautify_radius_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.BeautifyCornerRadius,
            NumberBoxMin = 0,
            NumberBoxMax = 64,
            NumberBoxSmallChange = 2,
            NumberBoxLargeChange = 8,
        },
        new PluginAdditionalOption()
        {
            Key = OptionBeautifyShadow,
            DisplayLabel = Properties.Resources.opt_beautify_shadow_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.BeautifyShadow,
        },
        new PluginAdditionalOption()
        {
            Key = OptionBeautifyBackgroundColorHex,
            DisplayLabel = Properties.Resources.opt_beautify_bg_label,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.BeautifyBackgroundColorHex,
            PlaceholderText = "#FFFFFF",
        },
        new PluginAdditionalOption()
        {
            Key = OptionHistoryEnabled,
            DisplayLabel = Properties.Resources.opt_history_label,
            DisplayDescription = Properties.Resources.opt_history_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.HistoryEnabled,
        },
        new PluginAdditionalOption()
        {
            Key = OptionCaptureDelayMs,
            DisplayLabel = Properties.Resources.opt_delay_label,
            DisplayDescription = Properties.Resources.opt_delay_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.CaptureDelayMs,
            NumberBoxMin = 0,
            NumberBoxMax = 2000,
            NumberBoxSmallChange = 10,
            NumberBoxLargeChange = 100,
        },
        new PluginAdditionalOption()
        {
            Key = OptionScrollIntervalMs,
            DisplayLabel = Properties.Resources.opt_scroll_interval_label,
            DisplayDescription = Properties.Resources.opt_scroll_interval_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.ScrollIntervalMs,
            NumberBoxMin = 50,
            NumberBoxMax = 1000,
            NumberBoxSmallChange = 10,
            NumberBoxLargeChange = 50,
        },
        new PluginAdditionalOption()
        {
            Key = OptionScrollMaxTiles,
            DisplayLabel = Properties.Resources.opt_scroll_maxtiles_label,
            DisplayDescription = Properties.Resources.opt_scroll_maxtiles_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.ScrollMaxTiles,
            NumberBoxMin = 10,
            NumberBoxMax = 500,
            NumberBoxSmallChange = 10,
            NumberBoxLargeChange = 50,
        },
        new PluginAdditionalOption()
        {
            Key = OptionUiLanguage,
            DisplayLabel = Properties.Resources.opt_ui_lang_label,
            DisplayDescription = Properties.Resources.opt_ui_lang_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = UiLanguageHelper.ToPersistedValue(_settings.UiLanguage),
            PlaceholderText = "system | en | zh-CN",
        },
        HotkeyOption(HotkeyAction.Region),
        HotkeyOption(HotkeyAction.FullScreen),
        HotkeyOption(HotkeyAction.ActiveWindow),
        HotkeyOption(HotkeyAction.History),
        HotkeyOption(HotkeyAction.ClipboardEdit),
        HotkeyOption(HotkeyAction.RepeatLastSelection),

        new PluginAdditionalOption()
        {
            Key = OptionOcrBackend,
            DisplayLabel = Properties.Resources.opt_ocr_backend_label,
            DisplayDescription = Properties.Resources.opt_ocr_backend_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
            ComboBoxValue = (int)_settings.OcrBackend,
            ComboBoxItems =
            [
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_backend_auto, "0"),
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_backend_cpu, "1"),
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_backend_vulkan, "2"),
            ],
        },
        new PluginAdditionalOption()
        {
            Key = OptionPrewarmOcrOnCapture,
            DisplayLabel = Properties.Resources.opt_prewarm_ocr_label,
            DisplayDescription = Properties.Resources.opt_prewarm_ocr_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.PrewarmOcrOnCapture,
        },
        new PluginAdditionalOption()
        {
            Key = OptionTranslatorProvider,
            DisplayLabel = Properties.Resources.opt_tr_provider_label,
            DisplayDescription = Properties.Resources.opt_tr_provider_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
            ComboBoxValue = (int)_settings.TranslatorProvider,
            ComboBoxItems =
            [
                new KeyValuePair<string, string>(Properties.Resources.opt_tr_provider_firefox_nmt, "5"),
                new KeyValuePair<string, string>(Properties.Resources.opt_tr_provider_off, "0"),
            ],
        },
        new PluginAdditionalOption()
        {
            Key = OptionFirefoxNmtModelDir,
            DisplayLabel = Properties.Resources.opt_tr_fnmt_dir_label,
            DisplayDescription = Properties.Resources.opt_tr_fnmt_dir_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.FirefoxNmtModelDir,
            PlaceholderText = FirefoxNmt.Models.MozillaModelManager.DefaultModelDirectory,
        },
        new PluginAdditionalOption()
        {
            Key = OptionFirefoxNmtSourceLanguage,
            DisplayLabel = Properties.Resources.opt_tr_fnmt_src_label,
            DisplayDescription = Properties.Resources.opt_tr_fnmt_src_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = string.IsNullOrWhiteSpace(_settings.FirefoxNmtSourceLanguage) ? "auto" : _settings.FirefoxNmtSourceLanguage,
            PlaceholderText = "auto | en | ja | zh-Hans",
        },
        new PluginAdditionalOption()
        {
            Key = OptionFirefoxNmtOfflineMode,
            DisplayLabel = Properties.Resources.opt_tr_fnmt_offline_label,
            DisplayDescription = Properties.Resources.opt_tr_fnmt_offline_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.FirefoxNmtOfflineMode,
        },
        new PluginAdditionalOption()
        {
            Key = OptionFirefoxNmtIdleUnloadMinutes,
            DisplayLabel = Properties.Resources.opt_tr_fnmt_idle_label,
            DisplayDescription = Properties.Resources.opt_tr_fnmt_idle_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.FirefoxNmtIdleUnloadMinutes,
            NumberBoxMin = 0,
            NumberBoxMax = FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes,
            NumberBoxSmallChange = 1,
            NumberBoxLargeChange = 10,
        },
        new PluginAdditionalOption()
        {
            Key = OptionUnloadFirefoxNmt,
            DisplayLabel = Properties.Resources.opt_tr_fnmt_unload_label,
            DisplayDescription = Properties.Resources.opt_tr_fnmt_unload_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = false,
        },
        new PluginAdditionalOption()
        {
            Key = OptionTargetLanguage,
            DisplayLabel = Properties.Resources.opt_tr_lang_label,
            DisplayDescription = Properties.Resources.opt_tr_lang_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.TargetLanguage,
            PlaceholderText = "简体中文",
        },
        new PluginAdditionalOption()
        {
            Key = OptionTranslationCacheEnabled,
            DisplayLabel = Properties.Resources.opt_tr_cache_label,
            DisplayDescription = Properties.Resources.opt_tr_cache_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.TranslationCacheEnabled,
        },
        new PluginAdditionalOption()
        {
            Key = OptionPrewarmTranslatorOnTranslate,
            DisplayLabel = Properties.Resources.opt_prewarm_translator_label,
            DisplayDescription = Properties.Resources.opt_prewarm_translator_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.PrewarmTranslatorOnTranslate,
        },
        new PluginAdditionalOption()
        {
            Key = OptionLocalApiEnabled,
            DisplayLabel = Properties.Resources.opt_local_api_enabled_label,
            DisplayDescription = Properties.Resources.opt_local_api_enabled_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.LocalApiEnabled,
        },
        new PluginAdditionalOption()
        {
            Key = OptionLocalApiPort,
            DisplayLabel = Properties.Resources.opt_local_api_port_label,
            DisplayDescription = Properties.Resources.opt_local_api_port_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
            NumberValue = _settings.LocalApiPort,
        },
        new PluginAdditionalOption()
        {
            Key = OptionLocalApiToken,
            DisplayLabel = Properties.Resources.opt_local_api_token_label,
            DisplayDescription = Properties.Resources.opt_local_api_token_desc,

            // Never show the protected token here; the dedicated settings window
            // shows/copies the plaintext value. Empty = keep the current token.
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = string.Empty,
            PlaceholderText = Properties.Resources.opt_local_api_token_placeholder,
        },
        new PluginAdditionalOption()
        {
            Key = OptionLocalApiAllowedOrigins,
            DisplayLabel = Properties.Resources.opt_local_api_origins_label,
            DisplayDescription = Properties.Resources.opt_local_api_origins_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.LocalApiAllowedOrigins,
            PlaceholderText = "chrome-extension://…",
        },
        new PluginAdditionalOption()
        {
            Key = OptionCheckForUpdates,
            DisplayLabel = Properties.Resources.opt_check_updates_label,
            DisplayDescription = Properties.Resources.opt_check_updates_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.CheckForUpdates,
        },
        new PluginAdditionalOption()
        {
            Key = OptionVerboseScrollLogging,
            DisplayLabel = Properties.Resources.opt_verbose_scroll_label,
            DisplayDescription = Properties.Resources.opt_verbose_scroll_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
            Value = _settings.VerboseScrollLogging,
        },
    };

    /// <summary>One global-hotkey textbox option (empty = that action disabled).</summary>
    private PluginAdditionalOption HotkeyOption(HotkeyAction action) => new PluginAdditionalOption()
    {
        Key = HotkeyBindings.OptionKey(action),
        DisplayLabel = HotkeyBindings.Label(action),
        DisplayDescription = Properties.Resources.opt_hotkey_desc,
        PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
        TextValue = HotkeyBindings.Get(_settings, action),
        PlaceholderText = Properties.Resources.opt_hotkey_placeholder,
    };

    public Control CreateSettingPanel()
    {
        // Prefer Run → Settings command + AdditionalOptions on the PowerToys page.
        // Returning a custom panel is optional and easy to break across PT versions.
        throw new NotImplementedException();
    }

    public void UpdateSettings(PowerLauncherPluginSettings settings)
    {
        // The host can deliver a queued settings change after Dispose;
        // applying it would resurrect the hotkey service, the snip STA and
        // the local API past shutdown. Init clears _disposed again.
        if (_disposed)
        {
            return;
        }

        var options = settings?.AdditionalOptions;
        if (options == null)
        {
            return;
        }

        _settings.SaveDirectory = options.FirstOrDefault(x => x.Key == OptionSaveDirectory)?.TextValue ?? string.Empty;
        _settings.CopyAfterCapture = options.FirstOrDefault(x => x.Key == OptionCopyAfterCapture)?.Value ?? true;
        _settings.NotifyOnCopy = options.FirstOrDefault(x => x.Key == OptionNotifyOnCopy)?.Value ?? false;
        _settings.AutoSaveAfterCapture = options.FirstOrDefault(x => x.Key == OptionAutoSaveAfterCapture)?.Value ?? false;

        // Missing options (settings from an older version) keep current values.
        var fileNameTemplate = options.FirstOrDefault(x => x.Key == OptionFileNameTemplate)?.TextValue;
        if (fileNameTemplate != null)
        {
            _settings.FileNameTemplate = fileNameTemplate.Trim();
        }

        var jpegQuality = options.FirstOrDefault(x => x.Key == OptionJpegQuality)?.NumberValue;
        if (jpegQuality.HasValue)
        {
            _settings.JpegQuality = (int)Math.Clamp(jpegQuality.Value, 1, 100);
        }

        // Screenshot history is opt-in (default off). A persisted true from
        // a version where it defaulted on is not proof of consent, so the
        // first UpdateSettings runs the one-shot migration: legacy true is
        // kept only when history entries already exist, otherwise it is
        // turned off and marked as decided. Later toggles (including via
        // the PowerToys Settings page, which bypasses the persister) are
        // explicit choices; turning it off invalidates queued recordings.
        bool wasHistoryEnabled = _settings.HistoryEnabled;
        var historyOpt = options.FirstOrDefault(x => x.Key == OptionHistoryEnabled);
        if (historyOpt != null)
        {
            _settings.HistoryEnabled = historyOpt.Value;
        }

        if (System.Threading.Interlocked.Exchange(ref _historyMigrationDone, 1) == 0)
        {
            SnipSettingsPersister.MigrateLegacyHistoryDefault(
                _settings,
                () => ScreenshotHistoryStore.Default.Count > 0,
                HistorySettingsPathOverrideForTests);
        }
        else if (wasHistoryEnabled && !_settings.HistoryEnabled)
        {
            ScreenshotHistoryStore.Default.InvalidatePendingAdds();
        }

        var delay = options.FirstOrDefault(x => x.Key == OptionCaptureDelayMs)?.NumberValue;
        if (delay.HasValue && delay.Value >= 0)
        {
            _settings.CaptureDelayMs = (int)Math.Clamp(delay.Value, 0, 2000);
        }

        var scrollInterval = options.FirstOrDefault(x => x.Key == OptionScrollIntervalMs)?.NumberValue;
        if (scrollInterval.HasValue)
        {
            _settings.ScrollIntervalMs = (int)Math.Clamp(scrollInterval.Value, 50, 1000);
        }

        var scrollMax = options.FirstOrDefault(x => x.Key == OptionScrollMaxTiles)?.NumberValue;
        if (scrollMax.HasValue)
        {
            _settings.ScrollMaxTiles = (int)Math.Clamp(scrollMax.Value, 10, 500);
        }

        _settings.CheckForUpdates = options.FirstOrDefault(x => x.Key == OptionCheckForUpdates)?.Value ?? false;
        _settings.VerboseScrollLogging = options.FirstOrDefault(x => x.Key == OptionVerboseScrollLogging)?.Value ?? false;
        SnipVerbose.ScrollLogging = _settings.VerboseScrollLogging;

        var strokeHex = options.FirstOrDefault(x => x.Key == "LastStrokeColorHex")?.TextValue;
        if (!string.IsNullOrWhiteSpace(strokeHex))
        {
            _settings.LastStrokeColorHex = strokeHex.Trim();
        }

        // Hidden editor-owned option (recent custom colors); absent in
        // settings from older versions, which simply means none yet.
        var recentColors = options.FirstOrDefault(x => x.Key == "RecentColors")?.TextValue;
        if (recentColors != null)
        {
            _settings.RecentColors = recentColors;
        }

        var textBgEnabled = options.FirstOrDefault(x => x.Key == OptionTextBackgroundEnabled);
        if (textBgEnabled != null)
        {
            _settings.TextBackgroundEnabled = textBgEnabled.Value;
        }

        var textBgColor = options.FirstOrDefault(x => x.Key == OptionTextBackgroundColorHex)?.TextValue;
        if (!string.IsNullOrWhiteSpace(textBgColor))
        {
            _settings.TextBackgroundColorHex = textBgColor.Trim();
        }

        var textBgOpacity = options.FirstOrDefault(x => x.Key == OptionTextBackgroundOpacityPercent)?.NumberValue;
        if (textBgOpacity.HasValue)
        {
            _settings.TextBackgroundOpacityPercent = (int)Math.Clamp(textBgOpacity.Value, 0, 100);
        }

        var beautifyEnabled = options.FirstOrDefault(x => x.Key == OptionBeautifyEnabled);
        if (beautifyEnabled != null)
        {
            _settings.BeautifyEnabled = beautifyEnabled.Value;
        }

        var beautifyPadding = options.FirstOrDefault(x => x.Key == OptionBeautifyPadding)?.NumberValue;
        if (beautifyPadding.HasValue)
        {
            _settings.BeautifyPadding = (int)Math.Clamp(beautifyPadding.Value, 0, 256);
        }

        var beautifyRadius = options.FirstOrDefault(x => x.Key == OptionBeautifyCornerRadius)?.NumberValue;
        if (beautifyRadius.HasValue)
        {
            _settings.BeautifyCornerRadius = (int)Math.Clamp(beautifyRadius.Value, 0, 64);
        }

        var beautifyShadow = options.FirstOrDefault(x => x.Key == OptionBeautifyShadow);
        if (beautifyShadow != null)
        {
            _settings.BeautifyShadow = beautifyShadow.Value;
        }

        var beautifyBg = options.FirstOrDefault(x => x.Key == OptionBeautifyBackgroundColorHex)?.TextValue;
        if (beautifyBg != null)
        {
            _settings.BeautifyBackgroundColorHex = beautifyBg.Trim();
        }

        var strokeWidth = options.FirstOrDefault(x => x.Key == "LastStrokeWidth")?.NumberValue;
        if (strokeWidth.HasValue && strokeWidth.Value > 0)
        {
            _settings.LastStrokeWidth = Math.Clamp(strokeWidth.Value, 1.0, 24.0);
        }

        // Hidden option written by the capture flow (repeat last selection);
        // absent in settings from older versions, which simply means none yet.
        var lastSelection = options.FirstOrDefault(x => x.Key == "LastSelection")?.TextValue;
        if (lastSelection != null)
        {
            _settings.LastSelection = lastSelection;
            SnipController.SeedLastSelection(lastSelection);
        }

        // Missing option (settings written by an older version without the
        // per-action hotkeys) keeps the current value instead of clearing it;
        // a present-but-empty option is an explicit disable.
        foreach (var action in HotkeyBindings.All)
        {
            var hotkey = options.FirstOrDefault(x => x.Key == HotkeyBindings.OptionKey(action))?.TextValue;
            if (hotkey != null)
            {
                HotkeyBindings.Set(_settings, action, HotkeyParser.Normalize(hotkey));
            }
        }

        // PaddleOCR is the only engine: a legacy persisted OcrEngine value
        // is no longer read, and any in-memory legacy value is migrated
        // here. The next settings save persists SimdPaddle over the old
        // entry (see BuildPatchesFromSettings).
        SnipSettingsPersister.MigrateLegacyOcrEngine(_settings);

        var ocrBackendOpt = options.FirstOrDefault(x => x.Key == OptionOcrBackend);
        if (ocrBackendOpt != null
            && Enum.IsDefined(typeof(OcrBackendKind), ocrBackendOpt.ComboBoxValue))
        {
            _settings.OcrBackend = (OcrBackendKind)ocrBackendOpt.ComboBoxValue;
        }

        var prewarmOcrOpt = options.FirstOrDefault(x => x.Key == OptionPrewarmOcrOnCapture);
        if (prewarmOcrOpt != null)
        {
            _settings.PrewarmOcrOnCapture = prewarmOcrOpt.Value;
        }

        var providerOpt = options.FirstOrDefault(x => x.Key == OptionTranslatorProvider);
        if (providerOpt != null)
        {
            _settings.TranslatorProvider = Enum.IsDefined(typeof(TranslatorProvider), providerOpt.ComboBoxValue)
                ? (TranslatorProvider)providerOpt.ComboBoxValue
                : TranslatorProvider.FirefoxNmt;
        }

        _settings.TargetLanguage = options.FirstOrDefault(x => x.Key == OptionTargetLanguage)?.TextValue
            ?? _settings.TargetLanguage;
        if (string.IsNullOrWhiteSpace(_settings.TargetLanguage))
        {
            _settings.TargetLanguage = "简体中文";
        }

        var cacheOpt = options.FirstOrDefault(x => x.Key == OptionTranslationCacheEnabled);
        if (cacheOpt != null)
        {
            _settings.TranslationCacheEnabled = cacheOpt.Value;
        }

        var prewarmTranslatorOpt = options.FirstOrDefault(x => x.Key == OptionPrewarmTranslatorOnTranslate);
        if (prewarmTranslatorOpt != null)
        {
            _settings.PrewarmTranslatorOnTranslate = prewarmTranslatorOpt.Value;
        }

        var localApiEnabledOpt = options.FirstOrDefault(x => x.Key == OptionLocalApiEnabled);
        if (localApiEnabledOpt != null)
        {
            _settings.LocalApiEnabled = localApiEnabledOpt.Value;
        }

        var localApiPortOpt = options.FirstOrDefault(x => x.Key == OptionLocalApiPort);
        if (localApiPortOpt != null)
        {
            _settings.LocalApiPort = (int)Math.Clamp(localApiPortOpt.NumberValue, 1024, 65535);
        }

        var storedLocalToken = options.FirstOrDefault(x => x.Key == OptionLocalApiToken)?.TextValue ?? string.Empty;
        if (string.IsNullOrWhiteSpace(storedLocalToken))
        {
            if (!string.IsNullOrEmpty(_settings.LocalApiToken))
            {
                EnsureProtectedSecretPersisted(OptionLocalApiToken, _settings.LocalApiToken);
            }
        }
        else
        {
            _settings.LocalApiToken = SecretProtector.Unprotect(storedLocalToken);
            if (SecretProtector.NeedsMigration(storedLocalToken)
                || !SecretProtector.IsProtected(storedLocalToken))
            {
                EnsureProtectedSecretPersisted(OptionLocalApiToken, _settings.LocalApiToken);
            }
        }

        _settings.LocalApiAllowedOrigins = options.FirstOrDefault(x => x.Key == OptionLocalApiAllowedOrigins)?.TextValue
            ?? _settings.LocalApiAllowedOrigins;

        _settings.UiLanguage = UiLanguageHelper.Normalize(
            options.FirstOrDefault(x => x.Key == OptionUiLanguage)?.TextValue ?? _settings.UiLanguage);
        if (_settings.UiLanguage == UiLanguageHelper.System)
        {
            _settings.UiLanguage = string.Empty;
        }

        _settings.FirefoxNmtModelDir = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtModelDir)?.TextValue?.Trim() ?? string.Empty;
        var fnmtSrc = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtSourceLanguage)?.TextValue?.Trim();
        _settings.FirefoxNmtSourceLanguage = string.IsNullOrWhiteSpace(fnmtSrc) ? "auto" : fnmtSrc;
        var fnmtOffline = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtOfflineMode);
        if (fnmtOffline != null)
        {
            _settings.FirefoxNmtOfflineMode = fnmtOffline.Value;
        }

        var fnmtIdle = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtIdleUnloadMinutes)?.NumberValue;
        if (fnmtIdle.HasValue)
        {
            _settings.FirefoxNmtIdleUnloadMinutes = (int)Math.Clamp(fnmtIdle.Value, 0, FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes);
        }

        FirefoxNmtTranslatorCache.ConfigureIdleUnload(_settings.FirefoxNmtIdleUnloadMinutes);
        var unloadFnmt = options.FirstOrDefault(x => x.Key == OptionUnloadFirefoxNmt);
        if (unloadFnmt is { Value: true })
        {
            unloadFnmt.Value = false;
            SafeFireAndForget.Run(() => UnloadFirefoxNmtAsync(), "Main.UnloadFirefoxNmtAsync", typeof(Main));
        }

        // Second disposed check at the tail: Dispose may have run while
        // the options above were being applied (this method can be queued
        // behind a long settings write). Resurrecting the hotkey service,
        // update checker or local API past shutdown is exactly what the
        // entry guard cannot prevent on its own.
        if (_disposed)
        {
            return;
        }

        UiLanguageHelper.Apply(_settings.UiLanguage);
        ApplyHotkeyRegistration();
        UpdateChecker.MaybeStart(_settings.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);

        // Unless-stopped variant closes the remaining race: if Dispose's
        // LocalTranslationApi.Stop() lands between the check above and
        // this call, the apply is refused instead of restarting the
        // server. Init's authoritative Apply re-enables it.
        LocalTranslationApi.TryApplyUnlessStopped(_settings);
    }

    private async Task UnloadFirefoxNmtAsync()
    {
        try
        {
            await FirefoxNmtTranslatorCache.UnloadAsync().ConfigureAwait(false);
            if (!_disposed)
            {
                Notify(Properties.Resources.opt_tr_fnmt_unload_done, string.Empty);
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip FirefoxNmt unload failed: {ex.Message}", ex, GetType());
        }
    }
}
