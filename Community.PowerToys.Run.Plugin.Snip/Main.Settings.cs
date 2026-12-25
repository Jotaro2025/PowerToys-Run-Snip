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
    // Serializes snapshot publication: UpdateSettings (host thread) and
    // the settings window's onSaved (UI thread) each clone the current
    // snapshot, build the next generation, and publish it wholesale.
    // Without the lock, two overlapping builds could publish in the
    // wrong order and silently roll back the other's changes.
    private readonly object _settingsPublishLock = new();

    // Option keys are persisted in PowerToys settings; keep them stable.
    private const string OptionSaveDirectory = "SaveDirectory";
    private const string OptionCopyAfterCapture = "CopyAfterCapture";
    private const string OptionNotifyOnCopy = "NotifyOnCopy";
    private const string OptionAutoSaveAfterCapture = "AutoSaveAfterCapture";
    private const string OptionFileNameTemplate = "FileNameTemplate";
    private const string OptionJpegQuality = "JpegQuality";
    private const string OptionDefaultSaveFormat = "DefaultSaveFormat";
    private const string OptionOpenFolderAfterSave = "OpenFolderAfterSave";
    private const string OptionGifFrameIntervalMs = "GifFrameIntervalMs";
    private const string OptionGifMaxDimension = "GifMaxDimension";
    private const string OptionGifMaxFrames = "GifMaxFrames";
    private const string OptionTextBackgroundEnabled = "TextBackgroundEnabled";
    private const string OptionTextBackgroundColorHex = "TextBackgroundColorHex";
    private const string OptionTextBackgroundOpacityPercent = "TextBackgroundOpacityPercent";
    private const string OptionBeautifyEnabled = "BeautifyEnabled";
    private const string OptionBeautifyPadding = "BeautifyPadding";
    private const string OptionBeautifyCornerRadius = "BeautifyCornerRadius";
    private const string OptionBeautifyShadow = "BeautifyShadow";
    private const string OptionBeautifyShadowIntensity = "BeautifyShadowIntensity";
    private const string OptionBeautifyBackgroundPreset = "BeautifyBackgroundPreset";
    private const string OptionBeautifyBackgroundColorHex = "BeautifyBackgroundColorHex";
    private const string OptionHistoryEnabled = "HistoryEnabled";
    private const string OptionHistoryRetentionDays = "HistoryRetentionDays";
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

    public IEnumerable<PluginAdditionalOption> AdditionalOptions
    {
        get
        {
            // One immutable snapshot for the whole list: a concurrent
            // UpdateSettings publishes a new instance instead of mutating
            // fields under this enumeration.
            var settings = _settings;
            return new List<PluginAdditionalOption>()
            {
            new PluginAdditionalOption()
            {
                Key = OptionSaveDirectory,
                DisplayLabel = Properties.Resources.opt_save_dir_label,
                DisplayDescription = Properties.Resources.opt_save_dir_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
                TextValue = settings.SaveDirectory,
                PlaceholderText = SnipSettings.DefaultSaveFolder,
            },
            new PluginAdditionalOption()
            {
                Key = OptionCopyAfterCapture,
                DisplayLabel = Properties.Resources.opt_copy_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.CopyAfterCapture,
            },
            new PluginAdditionalOption()
            {
                Key = OptionNotifyOnCopy,
                DisplayLabel = Properties.Resources.opt_notify_copy_label,
                DisplayDescription = Properties.Resources.opt_notify_copy_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.NotifyOnCopy,
            },
            new PluginAdditionalOption()
            {
                Key = OptionAutoSaveAfterCapture,
                DisplayLabel = Properties.Resources.opt_autosave_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.AutoSaveAfterCapture,
            },
            new PluginAdditionalOption()
            {
                Key = OptionFileNameTemplate,
                DisplayLabel = Properties.Resources.opt_filename_template_label,
                DisplayDescription = Properties.Resources.opt_filename_template_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
                TextValue = settings.FileNameTemplate,
                PlaceholderText = Services.FileNameTemplate.DefaultTemplate,
            },
            new PluginAdditionalOption()
            {
                Key = OptionJpegQuality,
                DisplayLabel = Properties.Resources.opt_jpeg_quality_label,
                DisplayDescription = Properties.Resources.opt_jpeg_quality_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.JpegQuality,
                NumberBoxMin = 1,
                NumberBoxMax = 100,
                NumberBoxSmallChange = 1,
                NumberBoxLargeChange = 10,
            },
            new PluginAdditionalOption()
            {
                Key = OptionDefaultSaveFormat,
                DisplayLabel = Properties.Resources.opt_default_save_format_label,
                DisplayDescription = Properties.Resources.opt_default_save_format_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
                ComboBoxValue = (int)settings.DefaultSaveFormat,
                ComboBoxItems =
                [
                    new KeyValuePair<string, string>("PNG", "0"),
                    new KeyValuePair<string, string>("JPEG", "1"),
                    new KeyValuePair<string, string>("BMP", "2"),
                    new KeyValuePair<string, string>("WebP", "3"),
                    new KeyValuePair<string, string>("TIFF", "4"),
                    new KeyValuePair<string, string>("GIF", "5"),
                ],
            },
            new PluginAdditionalOption()
            {
                Key = OptionOpenFolderAfterSave,
                DisplayLabel = Properties.Resources.opt_open_folder_after_save_label,
                DisplayDescription = Properties.Resources.opt_open_folder_after_save_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.OpenFolderAfterSave,
            },
            new PluginAdditionalOption()
            {
                Key = OptionGifFrameIntervalMs,
                DisplayLabel = Properties.Resources.opt_gif_interval_label,
                DisplayDescription = Properties.Resources.opt_gif_interval_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.GifFrameIntervalMs,
                NumberBoxMin = 20,
                NumberBoxMax = 1000,
                NumberBoxSmallChange = 10,
                NumberBoxLargeChange = 50,
            },
            new PluginAdditionalOption()
            {
                Key = OptionGifMaxDimension,
                DisplayLabel = Properties.Resources.opt_gif_max_dimension_label,
                DisplayDescription = Properties.Resources.opt_gif_max_dimension_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.GifMaxDimension,
                NumberBoxMin = 240,
                NumberBoxMax = 2560,
                NumberBoxSmallChange = 20,
                NumberBoxLargeChange = 160,
            },
            new PluginAdditionalOption()
            {
                Key = OptionGifMaxFrames,
                DisplayLabel = Properties.Resources.opt_gif_max_frames_label,
                DisplayDescription = Properties.Resources.opt_gif_max_frames_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.GifMaxFrames,
                NumberBoxMin = 10,
                NumberBoxMax = 600,
                NumberBoxSmallChange = 10,
                NumberBoxLargeChange = 50,
            },
            new PluginAdditionalOption()
            {
                Key = OptionTextBackgroundEnabled,
                DisplayLabel = Properties.Resources.opt_text_bg_label,
                DisplayDescription = Properties.Resources.opt_text_bg_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.TextBackgroundEnabled,
            },
            new PluginAdditionalOption()
            {
                Key = OptionTextBackgroundColorHex,
                DisplayLabel = Properties.Resources.opt_text_bg_color_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
                TextValue = settings.TextBackgroundColorHex,
                PlaceholderText = "#000000",
            },
            new PluginAdditionalOption()
            {
                Key = OptionTextBackgroundOpacityPercent,
                DisplayLabel = Properties.Resources.opt_text_bg_opacity_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.TextBackgroundOpacityPercent,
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
                Value = settings.BeautifyEnabled,
            },
            new PluginAdditionalOption()
            {
                Key = OptionBeautifyPadding,
                DisplayLabel = Properties.Resources.opt_beautify_padding_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.BeautifyPadding,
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
                NumberValue = settings.BeautifyCornerRadius,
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
                Value = settings.BeautifyShadow,
            },
            new PluginAdditionalOption()
            {
                Key = OptionBeautifyShadowIntensity,
                DisplayLabel = Properties.Resources.opt_beautify_shadow_intensity_label,
                DisplayDescription = Properties.Resources.opt_beautify_shadow_intensity_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.BeautifyShadowIntensity,
                NumberBoxMin = 0,
                NumberBoxMax = 100,
                NumberBoxSmallChange = 5,
                NumberBoxLargeChange = 10,
            },
            new PluginAdditionalOption()
            {
                Key = OptionBeautifyBackgroundPreset,
                DisplayLabel = Properties.Resources.opt_beautify_preset_label,
                DisplayDescription = Properties.Resources.opt_beautify_preset_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
                ComboBoxValue = (int)settings.BeautifyBackgroundPreset,
                ComboBoxItems =
                [
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_solid, "0"),
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_ocean, "1"),
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_sunset, "2"),
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_aurora, "3"),
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_lavender, "4"),
                    new KeyValuePair<string, string>(Properties.Resources.beautify_preset_graphite, "5"),
                ],
            },
            new PluginAdditionalOption()
            {
                Key = OptionBeautifyBackgroundColorHex,
                DisplayLabel = Properties.Resources.opt_beautify_bg_label,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
                TextValue = settings.BeautifyBackgroundColorHex,
                PlaceholderText = "#FFFFFF",
            },
            new PluginAdditionalOption()
            {
                Key = OptionHistoryEnabled,
                DisplayLabel = Properties.Resources.opt_history_label,
                DisplayDescription = Properties.Resources.opt_history_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.HistoryEnabled,
            },
            new PluginAdditionalOption()
            {
                Key = OptionHistoryRetentionDays,
                DisplayLabel = Properties.Resources.opt_history_retention_label,
                DisplayDescription = Properties.Resources.opt_history_retention_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.HistoryRetentionDays,
                NumberBoxMin = 0,
                NumberBoxMax = 3650,
                NumberBoxSmallChange = 1,
                NumberBoxLargeChange = 30,
            },
            new PluginAdditionalOption()
            {
                Key = OptionCaptureDelayMs,
                DisplayLabel = Properties.Resources.opt_delay_label,
                DisplayDescription = Properties.Resources.opt_delay_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.CaptureDelayMs,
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
                NumberValue = settings.ScrollIntervalMs,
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
                NumberValue = settings.ScrollMaxTiles,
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
                TextValue = UiLanguageHelper.ToPersistedValue(settings.UiLanguage),
                PlaceholderText = "system | en | zh-CN",
            },
            HotkeyOption(settings, HotkeyAction.Region),
            HotkeyOption(settings, HotkeyAction.FullScreen),
            HotkeyOption(settings, HotkeyAction.ActiveWindow),
            HotkeyOption(settings, HotkeyAction.History),
            HotkeyOption(settings, HotkeyAction.ClipboardEdit),
            HotkeyOption(settings, HotkeyAction.RepeatLastSelection),

            new PluginAdditionalOption()
            {
                Key = OptionOcrBackend,
                DisplayLabel = Properties.Resources.opt_ocr_backend_label,
                DisplayDescription = Properties.Resources.opt_ocr_backend_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
                ComboBoxValue = (int)settings.OcrBackend,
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
                Value = settings.PrewarmOcrOnCapture,
            },
            new PluginAdditionalOption()
            {
                Key = OptionTranslatorProvider,
                DisplayLabel = Properties.Resources.opt_tr_provider_label,
                DisplayDescription = Properties.Resources.opt_tr_provider_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
                ComboBoxValue = (int)settings.TranslatorProvider,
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
                TextValue = settings.FirefoxNmtModelDir,
                PlaceholderText = FirefoxNmt.Models.MozillaModelManager.DefaultModelDirectory,
            },
            new PluginAdditionalOption()
            {
                Key = OptionFirefoxNmtSourceLanguage,
                DisplayLabel = Properties.Resources.opt_tr_fnmt_src_label,
                DisplayDescription = Properties.Resources.opt_tr_fnmt_src_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
                TextValue = string.IsNullOrWhiteSpace(settings.FirefoxNmtSourceLanguage) ? "auto" : settings.FirefoxNmtSourceLanguage,
                PlaceholderText = "auto | en | ja | zh-Hans",
            },
            new PluginAdditionalOption()
            {
                Key = OptionFirefoxNmtOfflineMode,
                DisplayLabel = Properties.Resources.opt_tr_fnmt_offline_label,
                DisplayDescription = Properties.Resources.opt_tr_fnmt_offline_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.FirefoxNmtOfflineMode,
            },
            new PluginAdditionalOption()
            {
                Key = OptionFirefoxNmtIdleUnloadMinutes,
                DisplayLabel = Properties.Resources.opt_tr_fnmt_idle_label,
                DisplayDescription = Properties.Resources.opt_tr_fnmt_idle_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.FirefoxNmtIdleUnloadMinutes,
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
                TextValue = settings.TargetLanguage,
                PlaceholderText = "简体中文",
            },
            new PluginAdditionalOption()
            {
                Key = OptionTranslationCacheEnabled,
                DisplayLabel = Properties.Resources.opt_tr_cache_label,
                DisplayDescription = Properties.Resources.opt_tr_cache_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.TranslationCacheEnabled,
            },
            new PluginAdditionalOption()
            {
                Key = OptionPrewarmTranslatorOnTranslate,
                DisplayLabel = Properties.Resources.opt_prewarm_translator_label,
                DisplayDescription = Properties.Resources.opt_prewarm_translator_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.PrewarmTranslatorOnTranslate,
            },
            new PluginAdditionalOption()
            {
                Key = OptionLocalApiEnabled,
                DisplayLabel = Properties.Resources.opt_local_api_enabled_label,
                DisplayDescription = Properties.Resources.opt_local_api_enabled_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.LocalApiEnabled,
            },
            new PluginAdditionalOption()
            {
                Key = OptionLocalApiPort,
                DisplayLabel = Properties.Resources.opt_local_api_port_label,
                DisplayDescription = Properties.Resources.opt_local_api_port_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Numberbox,
                NumberValue = settings.LocalApiPort,
                NumberBoxMin = 1024,
                NumberBoxMax = 65535,
                NumberBoxSmallChange = 1,
                NumberBoxLargeChange = 100,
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
                TextValue = settings.LocalApiAllowedOrigins,
                PlaceholderText = "chrome-extension://…",
            },
            new PluginAdditionalOption()
            {
                Key = OptionCheckForUpdates,
                DisplayLabel = Properties.Resources.opt_check_updates_label,
                DisplayDescription = Properties.Resources.opt_check_updates_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.CheckForUpdates,
            },
            new PluginAdditionalOption()
            {
                Key = OptionVerboseScrollLogging,
                DisplayLabel = Properties.Resources.opt_verbose_scroll_label,
                DisplayDescription = Properties.Resources.opt_verbose_scroll_desc,
                PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Checkbox,
                Value = settings.VerboseScrollLogging,
            },
            };
        }
    }

    /// <summary>One global-hotkey textbox option (empty = that action disabled).</summary>
    private static PluginAdditionalOption HotkeyOption(SnipSettings settings, HotkeyAction action) => new PluginAdditionalOption()
    {
        Key = HotkeyBindings.OptionKey(action),
        DisplayLabel = HotkeyBindings.Label(action),
        DisplayDescription = Properties.Resources.opt_hotkey_desc,
        PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
        TextValue = HotkeyBindings.Get(settings, action),
        PlaceholderText = Properties.Resources.opt_hotkey_placeholder,
    };

    public Control CreateSettingPanel()
    {
        // Prefer Run → Settings command + AdditionalOptions on the PowerToys page.
        // Returning a custom panel is optional and easy to break across PT versions.
        throw new NotImplementedException();
    }

    /// <summary>
    /// Clamps a Numberbox option into range. NaN (an emptied Numberbox on
    /// the PowerToys settings page) keeps the current value instead of
    /// publishing (int)NaN == int.MinValue into the snapshot, where it
    /// would surface in the settings window and AdditionalOptions.
    /// </summary>
    internal static int ClampOption(double value, int min, int max, int fallback)
        => double.IsNaN(value) ? fallback : (int)Math.Clamp(value, min, max);

    public void UpdateSettings(PowerLauncherPluginSettings settings)
    {
        lock (_settingsPublishLock)
        {
            UpdateSettingsLocked(settings);
        }
    }

    private void UpdateSettingsLocked(PowerLauncherPluginSettings settings)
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

        // Build the next generation on a clone and publish it wholesale at
        // the end: readers holding the previous snapshot keep a consistent
        // view, and nobody observes a half-applied option set.
        var next = _settings.Clone();

        // Missing options keep the current snapshot's values (like every
        // other option below): a partial option list — older settings
        // file, host delivering only part of the set — must not silently
        // reset the save directory or copy behavior to defaults. On the
        // first load the clone already carries the defaults.
        next.SaveDirectory = options.FirstOrDefault(x => x.Key == OptionSaveDirectory)?.TextValue ?? next.SaveDirectory;
        next.CopyAfterCapture = options.FirstOrDefault(x => x.Key == OptionCopyAfterCapture)?.Value ?? next.CopyAfterCapture;
        next.NotifyOnCopy = options.FirstOrDefault(x => x.Key == OptionNotifyOnCopy)?.Value ?? next.NotifyOnCopy;
        next.AutoSaveAfterCapture = options.FirstOrDefault(x => x.Key == OptionAutoSaveAfterCapture)?.Value ?? next.AutoSaveAfterCapture;

        // Missing options (settings from an older version) keep current values.
        var fileNameTemplate = options.FirstOrDefault(x => x.Key == OptionFileNameTemplate)?.TextValue;
        if (fileNameTemplate != null)
        {
            next.FileNameTemplate = fileNameTemplate.Trim();
        }

        var jpegQuality = options.FirstOrDefault(x => x.Key == OptionJpegQuality)?.NumberValue;
        if (jpegQuality.HasValue)
        {
            next.JpegQuality = ClampOption(jpegQuality.Value, 1, 100, next.JpegQuality);
        }

        // Newer options: absent in settings from an older version, which
        // keeps the clone's current (default = old behavior) values.
        var saveFormatOpt = options.FirstOrDefault(x => x.Key == OptionDefaultSaveFormat);
        if (saveFormatOpt != null && Enum.IsDefined(typeof(ImageFileFormat), saveFormatOpt.ComboBoxValue))
        {
            next.DefaultSaveFormat = (ImageFileFormat)saveFormatOpt.ComboBoxValue;
        }

        var openFolderOpt = options.FirstOrDefault(x => x.Key == OptionOpenFolderAfterSave);
        if (openFolderOpt != null)
        {
            next.OpenFolderAfterSave = openFolderOpt.Value;
        }

        var gifInterval = options.FirstOrDefault(x => x.Key == OptionGifFrameIntervalMs)?.NumberValue;
        if (gifInterval.HasValue)
        {
            next.GifFrameIntervalMs = ClampOption(gifInterval.Value, 20, 1000, next.GifFrameIntervalMs);
        }

        var gifMaxDimension = options.FirstOrDefault(x => x.Key == OptionGifMaxDimension)?.NumberValue;
        if (gifMaxDimension.HasValue)
        {
            next.GifMaxDimension = ClampOption(gifMaxDimension.Value, 240, 2560, next.GifMaxDimension);
        }

        var gifMaxFrames = options.FirstOrDefault(x => x.Key == OptionGifMaxFrames)?.NumberValue;
        if (gifMaxFrames.HasValue)
        {
            next.GifMaxFrames = ClampOption(gifMaxFrames.Value, 10, 600, next.GifMaxFrames);
        }

        // Screenshot history is opt-in (default off). A persisted true from
        // a version where it defaulted on is not proof of consent, so the
        // first UpdateSettings runs the one-shot migration: legacy true is
        // kept only when history entries already exist, otherwise it is
        // turned off and marked as decided. Later toggles (including via
        // the PowerToys Settings page, which bypasses the persister) are
        // explicit choices; turning it off invalidates queued recordings.
        bool wasHistoryEnabled = next.HistoryEnabled;
        var historyOpt = options.FirstOrDefault(x => x.Key == OptionHistoryEnabled);
        if (historyOpt != null)
        {
            next.HistoryEnabled = historyOpt.Value;
        }

        if (System.Threading.Interlocked.Exchange(ref _historyMigrationDone, 1) == 0)
        {
            SnipSettingsPersister.MigrateLegacyHistoryDefault(
                next,
                () => ScreenshotHistoryStore.Default.Count > 0,
                HistorySettingsPathOverrideForTests);
        }
        else if (wasHistoryEnabled && !next.HistoryEnabled)
        {
            ScreenshotHistoryStore.Default.InvalidatePendingAdds();
        }

        var historyRetention = options.FirstOrDefault(x => x.Key == OptionHistoryRetentionDays)?.NumberValue;
        if (historyRetention.HasValue)
        {
            next.HistoryRetentionDays = ClampOption(historyRetention.Value, 0, 3650, next.HistoryRetentionDays);
        }

        var delay = options.FirstOrDefault(x => x.Key == OptionCaptureDelayMs)?.NumberValue;
        if (delay.HasValue && delay.Value >= 0)
        {
            next.CaptureDelayMs = ClampOption(delay.Value, 0, 2000, next.CaptureDelayMs);
        }

        var scrollInterval = options.FirstOrDefault(x => x.Key == OptionScrollIntervalMs)?.NumberValue;
        if (scrollInterval.HasValue)
        {
            next.ScrollIntervalMs = ClampOption(scrollInterval.Value, 50, 1000, next.ScrollIntervalMs);
        }

        var scrollMax = options.FirstOrDefault(x => x.Key == OptionScrollMaxTiles)?.NumberValue;
        if (scrollMax.HasValue)
        {
            next.ScrollMaxTiles = ClampOption(scrollMax.Value, 10, 500, next.ScrollMaxTiles);
        }

        next.CheckForUpdates = options.FirstOrDefault(x => x.Key == OptionCheckForUpdates)?.Value ?? next.CheckForUpdates;
        next.VerboseScrollLogging = options.FirstOrDefault(x => x.Key == OptionVerboseScrollLogging)?.Value ?? next.VerboseScrollLogging;
        SnipVerbose.ScrollLogging = next.VerboseScrollLogging;

        var strokeHex = options.FirstOrDefault(x => x.Key == "LastStrokeColorHex")?.TextValue;
        if (!string.IsNullOrWhiteSpace(strokeHex))
        {
            next.LastStrokeColorHex = strokeHex.Trim();
        }

        // Hidden editor-owned option (recent custom colors); absent in
        // settings from older versions, which simply means none yet.
        var recentColors = options.FirstOrDefault(x => x.Key == "RecentColors")?.TextValue;
        if (recentColors != null)
        {
            next.RecentColors = recentColors;
        }

        var textBgEnabled = options.FirstOrDefault(x => x.Key == OptionTextBackgroundEnabled);
        if (textBgEnabled != null)
        {
            next.TextBackgroundEnabled = textBgEnabled.Value;
        }

        var textBgColor = options.FirstOrDefault(x => x.Key == OptionTextBackgroundColorHex)?.TextValue;
        if (!string.IsNullOrWhiteSpace(textBgColor))
        {
            next.TextBackgroundColorHex = textBgColor.Trim();
        }

        var textBgOpacity = options.FirstOrDefault(x => x.Key == OptionTextBackgroundOpacityPercent)?.NumberValue;
        if (textBgOpacity.HasValue)
        {
            next.TextBackgroundOpacityPercent = ClampOption(textBgOpacity.Value, 0, 100, next.TextBackgroundOpacityPercent);
        }

        var beautifyEnabled = options.FirstOrDefault(x => x.Key == OptionBeautifyEnabled);
        if (beautifyEnabled != null)
        {
            next.BeautifyEnabled = beautifyEnabled.Value;
        }

        var beautifyPadding = options.FirstOrDefault(x => x.Key == OptionBeautifyPadding)?.NumberValue;
        if (beautifyPadding.HasValue)
        {
            next.BeautifyPadding = ClampOption(beautifyPadding.Value, 0, 256, next.BeautifyPadding);
        }

        var beautifyRadius = options.FirstOrDefault(x => x.Key == OptionBeautifyCornerRadius)?.NumberValue;
        if (beautifyRadius.HasValue)
        {
            next.BeautifyCornerRadius = ClampOption(beautifyRadius.Value, 0, 64, next.BeautifyCornerRadius);
        }

        var beautifyShadow = options.FirstOrDefault(x => x.Key == OptionBeautifyShadow);
        if (beautifyShadow != null)
        {
            next.BeautifyShadow = beautifyShadow.Value;
        }

        var beautifyShadowIntensity = options.FirstOrDefault(x => x.Key == OptionBeautifyShadowIntensity)?.NumberValue;
        if (beautifyShadowIntensity.HasValue)
        {
            next.BeautifyShadowIntensity = ClampOption(beautifyShadowIntensity.Value, 0, 100, next.BeautifyShadowIntensity);
        }

        var beautifyPresetOpt = options.FirstOrDefault(x => x.Key == OptionBeautifyBackgroundPreset);
        if (beautifyPresetOpt != null && Enum.IsDefined(typeof(BeautifyBackgroundPreset), beautifyPresetOpt.ComboBoxValue))
        {
            next.BeautifyBackgroundPreset = (BeautifyBackgroundPreset)beautifyPresetOpt.ComboBoxValue;
        }

        var beautifyBg = options.FirstOrDefault(x => x.Key == OptionBeautifyBackgroundColorHex)?.TextValue;
        if (beautifyBg != null)
        {
            next.BeautifyBackgroundColorHex = beautifyBg.Trim();
        }

        var strokeWidth = options.FirstOrDefault(x => x.Key == "LastStrokeWidth")?.NumberValue;
        if (strokeWidth.HasValue && strokeWidth.Value > 0)
        {
            next.LastStrokeWidth = double.IsNaN(strokeWidth.Value) ? next.LastStrokeWidth : Math.Clamp(strokeWidth.Value, 1.0, 24.0);
        }

        // Hidden option written by the capture flow (repeat last selection);
        // absent in settings from older versions, which simply means none yet.
        var lastSelection = options.FirstOrDefault(x => x.Key == "LastSelection")?.TextValue;
        if (lastSelection != null)
        {
            next.LastSelection = lastSelection;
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
                HotkeyBindings.Set(next, action, HotkeyParser.Normalize(hotkey));
            }
        }

        // PaddleOCR is the only engine: a legacy persisted OcrEngine value
        // is no longer read, and any in-memory legacy value is migrated
        // here. The next settings save persists SimdPaddle over the old
        // entry (see BuildPatchesFromSettings).
        SnipSettingsPersister.MigrateLegacyOcrEngine(next);

        var ocrBackendOpt = options.FirstOrDefault(x => x.Key == OptionOcrBackend);
        if (ocrBackendOpt != null
            && Enum.IsDefined(typeof(OcrBackendKind), ocrBackendOpt.ComboBoxValue))
        {
            next.OcrBackend = (OcrBackendKind)ocrBackendOpt.ComboBoxValue;
        }

        var prewarmOcrOpt = options.FirstOrDefault(x => x.Key == OptionPrewarmOcrOnCapture);
        if (prewarmOcrOpt != null)
        {
            next.PrewarmOcrOnCapture = prewarmOcrOpt.Value;
        }

        var providerOpt = options.FirstOrDefault(x => x.Key == OptionTranslatorProvider);
        if (providerOpt != null)
        {
            next.TranslatorProvider = Enum.IsDefined(typeof(TranslatorProvider), providerOpt.ComboBoxValue)
                ? (TranslatorProvider)providerOpt.ComboBoxValue
                : TranslatorProvider.FirefoxNmt;
        }

        next.TargetLanguage = options.FirstOrDefault(x => x.Key == OptionTargetLanguage)?.TextValue
            ?? next.TargetLanguage;
        if (string.IsNullOrWhiteSpace(next.TargetLanguage))
        {
            next.TargetLanguage = "简体中文";
        }

        var cacheOpt = options.FirstOrDefault(x => x.Key == OptionTranslationCacheEnabled);
        if (cacheOpt != null)
        {
            next.TranslationCacheEnabled = cacheOpt.Value;
        }

        var prewarmTranslatorOpt = options.FirstOrDefault(x => x.Key == OptionPrewarmTranslatorOnTranslate);
        if (prewarmTranslatorOpt != null)
        {
            next.PrewarmTranslatorOnTranslate = prewarmTranslatorOpt.Value;
        }

        var localApiEnabledOpt = options.FirstOrDefault(x => x.Key == OptionLocalApiEnabled);
        if (localApiEnabledOpt != null)
        {
            next.LocalApiEnabled = localApiEnabledOpt.Value;
        }

        var localApiPortOpt = options.FirstOrDefault(x => x.Key == OptionLocalApiPort);
        if (localApiPortOpt != null)
        {
            next.LocalApiPort = ClampOption(localApiPortOpt.NumberValue, 1024, 65535, next.LocalApiPort);
        }

        var storedLocalToken = options.FirstOrDefault(x => x.Key == OptionLocalApiToken)?.TextValue ?? string.Empty;
        if (string.IsNullOrWhiteSpace(storedLocalToken))
        {
            next.LocalApiTokenUndecryptable = false;
            if (!string.IsNullOrEmpty(next.LocalApiToken))
            {
                EnsureProtectedSecretPersisted(OptionLocalApiToken, next.LocalApiToken);
            }
        }
        else if (SecretProtector.TryUnprotect(storedLocalToken, out string plainLocalToken))
        {
            next.LocalApiToken = plainLocalToken;
            next.LocalApiTokenUndecryptable = false;
            if (SecretProtector.NeedsMigration(storedLocalToken))
            {
                EnsureProtectedSecretPersisted(OptionLocalApiToken, next.LocalApiToken);
            }
        }
        else
        {
            // A protected token exists but DPAPI cannot decrypt it here
            // (settings restored from another machine/user). Keep the
            // stored ciphertext untouched: flag it so no save or API
            // auto-generation overwrites it with an empty/new token.
            // Only an explicit regenerate in settings replaces it.
            next.LocalApiToken = string.Empty;
            next.LocalApiTokenUndecryptable = true;
        }

        next.LocalApiAllowedOrigins = options.FirstOrDefault(x => x.Key == OptionLocalApiAllowedOrigins)?.TextValue
            ?? next.LocalApiAllowedOrigins;

        next.UiLanguage = UiLanguageHelper.Normalize(
            options.FirstOrDefault(x => x.Key == OptionUiLanguage)?.TextValue ?? next.UiLanguage);
        if (next.UiLanguage == UiLanguageHelper.System)
        {
            next.UiLanguage = string.Empty;
        }

        next.FirefoxNmtModelDir = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtModelDir)?.TextValue?.Trim() ?? string.Empty;
        var fnmtSrc = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtSourceLanguage)?.TextValue?.Trim();
        next.FirefoxNmtSourceLanguage = string.IsNullOrWhiteSpace(fnmtSrc) ? "auto" : fnmtSrc;
        var fnmtOffline = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtOfflineMode);
        if (fnmtOffline != null)
        {
            next.FirefoxNmtOfflineMode = fnmtOffline.Value;
        }

        var fnmtIdle = options.FirstOrDefault(x => x.Key == OptionFirefoxNmtIdleUnloadMinutes)?.NumberValue;
        if (fnmtIdle.HasValue)
        {
            next.FirefoxNmtIdleUnloadMinutes = ClampOption(fnmtIdle.Value, 0, FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes, next.FirefoxNmtIdleUnloadMinutes);
        }

        FirefoxNmtTranslatorCache.ConfigureIdleUnload(next.FirefoxNmtIdleUnloadMinutes);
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

        _settings = next;
        UiLanguageHelper.Apply(next.UiLanguage);
        ApplyHotkeyRegistration(next);
        UpdateChecker.MaybeStart(next.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);

        // Unless-stopped variant closes the remaining race: if Dispose's
        // LocalTranslationApi.Stop() lands between the check above and
        // this call, the apply is refused instead of restarting the
        // server. Init's authoritative Apply re-enables it.
        LocalTranslationApi.TryApplyUnlessStopped(next);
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
