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
    private const string OptionCaptureDelayMs = "CaptureDelayMs";
    private const string OptionScrollIntervalMs = "ScrollIntervalMs";
    private const string OptionScrollMaxTiles = "ScrollMaxTiles";
    private const string OptionGlobalHotkey = "GlobalHotkey";
    private const string OptionTranslatorProvider = "TranslatorProvider";
    private const string OptionOcrEngine = "OcrEngine";
    private const string OptionOcrBackend = "OcrBackend";
    private const string OptionPrewarmOcrOnCapture = "PrewarmOcrOnCapture";
    private const string OptionWindowsOcrLanguage = "WindowsOcrLanguage";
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
        new PluginAdditionalOption()
        {
            Key = OptionGlobalHotkey,
            DisplayLabel = Properties.Resources.opt_hotkey_label,
            DisplayDescription = Properties.Resources.opt_hotkey_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = _settings.GlobalHotkey,
            PlaceholderText = Properties.Resources.opt_hotkey_placeholder,
        },

        new PluginAdditionalOption()
        {
            Key = OptionOcrEngine,
            DisplayLabel = Properties.Resources.opt_ocr_engine_label,
            DisplayDescription = Properties.Resources.opt_ocr_engine_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Combobox,
            ComboBoxValue = (int)_settings.OcrEngine,
            ComboBoxItems =
            [
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_engine_auto, "0"),
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_engine_wechat, "1"),
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_engine_windows, "2"),
                new KeyValuePair<string, string>(Properties.Resources.opt_ocr_engine_paddle, "3"),
            ],
        },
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
            Key = OptionWindowsOcrLanguage,
            DisplayLabel = Properties.Resources.opt_windows_ocr_lang_label,
            DisplayDescription = Properties.Resources.opt_windows_ocr_lang_desc,
            PluginOptionType = PluginAdditionalOption.AdditionalOptionType.Textbox,
            TextValue = string.IsNullOrWhiteSpace(_settings.WindowsOcrLanguage) ? "auto" : _settings.WindowsOcrLanguage,
            PlaceholderText = "auto | zh-Hans-CN | en-US",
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

    public Control CreateSettingPanel()
    {
        // Prefer Run → Settings command + AdditionalOptions on the PowerToys page.
        // Returning a custom panel is optional and easy to break across PT versions.
        throw new NotImplementedException();
    }

    public void UpdateSettings(PowerLauncherPluginSettings settings)
    {
        var options = settings?.AdditionalOptions;
        if (options == null)
        {
            return;
        }

        _settings.SaveDirectory = options.FirstOrDefault(x => x.Key == OptionSaveDirectory)?.TextValue ?? string.Empty;
        _settings.CopyAfterCapture = options.FirstOrDefault(x => x.Key == OptionCopyAfterCapture)?.Value ?? true;
        _settings.NotifyOnCopy = options.FirstOrDefault(x => x.Key == OptionNotifyOnCopy)?.Value ?? false;
        _settings.AutoSaveAfterCapture = options.FirstOrDefault(x => x.Key == OptionAutoSaveAfterCapture)?.Value ?? false;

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

        var strokeWidth = options.FirstOrDefault(x => x.Key == "LastStrokeWidth")?.NumberValue;
        if (strokeWidth.HasValue && strokeWidth.Value > 0)
        {
            _settings.LastStrokeWidth = Math.Clamp(strokeWidth.Value, 1.0, 24.0);
        }

        var hotkey = options.FirstOrDefault(x => x.Key == OptionGlobalHotkey)?.TextValue;
        _settings.GlobalHotkey = hotkey != null ? HotkeyParser.Normalize(hotkey) : string.Empty;

        var ocrOpt = options.FirstOrDefault(x => x.Key == OptionOcrEngine);
        if (ocrOpt != null && Enum.IsDefined(typeof(OcrEngineKind), ocrOpt.ComboBoxValue))
        {
            _settings.OcrEngine = (OcrEngineKind)ocrOpt.ComboBoxValue;
        }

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

        var ocrLang = options.FirstOrDefault(x => x.Key == OptionWindowsOcrLanguage)?.TextValue?.Trim();
        if (!string.IsNullOrEmpty(ocrLang))
        {
            _settings.WindowsOcrLanguage = ocrLang;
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
        WeChatOcrService.ConfigureIdleRecycle(_settings.FirefoxNmtIdleUnloadMinutes);
        var unloadFnmt = options.FirstOrDefault(x => x.Key == OptionUnloadFirefoxNmt);
        if (unloadFnmt is { Value: true })
        {
            unloadFnmt.Value = false;
            _ = UnloadFirefoxNmtAsync();
        }

        UiLanguageHelper.Apply(_settings.UiLanguage);
        ApplyHotkeyRegistration();
        UpdateChecker.MaybeStart(_settings.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
        LocalTranslationApi.Apply(_settings);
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
