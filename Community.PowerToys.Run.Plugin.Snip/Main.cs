// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library;
using Wox.Plugin;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip;

/// <summary>
/// PowerToys Run plugin that exposes the region screenshot editor
/// ported from the TDS screenshot tool.
/// </summary>
public partial class Main : IPlugin, IPluginI18n, ISettingProvider, IContextMenu, IDisposable
{
    private const string SettingsContextTag = "snip:settings";
    private const string ActionContextTag = "snip:action";

    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _lifecycleLock = new();
    private Task _startupTask = Task.CompletedTask;
    private PluginInitContext? _context;
    private bool _isLightTheme = true;
    private SnipSettings _settings = new SnipSettings();
    private GlobalHotkeyService? _hotkeyService;
    private bool _disposed;

    public string Name => Properties.Resources.plugin_name;

    public string Description => Properties.Resources.plugin_description;

    public static string PluginID => "7667E8C5E74948F7B2D6B5E7CED60783";

    public List<Result> Query(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var search = query.Search?.Trim() ?? string.Empty;
        string? inlineTranslateText = ExtractInlineTranslateText(search);
        if (inlineTranslateText != null)
        {
            return
            [
                CreateTextTranslateCommand(
                    string.IsNullOrWhiteSpace(inlineTranslateText)
                        ? Properties.Resources.cmd_text_translate_title
                        : $"{Properties.Resources.cmd_text_translate_title}: {inlineTranslateText}",
                    Properties.Resources.cmd_text_translate_subtitle,
                    inlineTranslateText,
                    score: 100),
            ];
        }

        var commands = new List<Result>
        {
            CreateRegionCommand(
                Properties.Resources.cmd_region_title,
                Properties.Resources.cmd_region_subtitle),
            CreateCaptureCommand(
                Properties.Resources.cmd_window_title,
                Properties.Resources.cmd_window_subtitle,
                CaptureKind.ActiveWindow),
            CreateCaptureCommand(
                Properties.Resources.cmd_fullscreen_title,
                Properties.Resources.cmd_fullscreen_subtitle,
                CaptureKind.FullScreen),
            CreateTextTranslateCommand(
                Properties.Resources.cmd_text_translate_title,
                Properties.Resources.cmd_text_translate_subtitle,
                initialText: null,
                score: 0),
            CreateSettingsCommand(
                Properties.Resources.cmd_settings_title,
                Properties.Resources.cmd_settings_subtitle),
        };

        if (string.IsNullOrEmpty(search))
        {
            return commands;
        }

        var filtered = commands
            .Where(r => r.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || (r.SubTitle?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
        return filtered;
    }

    private static string? ExtractInlineTranslateText(string search)
    {
        if (string.IsNullOrEmpty(search))
        {
            return null;
        }

        string[] prefixes = ["t ", "tr ", "translate ", "翻译 "];
        foreach (string prefix in prefixes)
        {
            if (search.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return search[prefix.Length..].Trim();
            }
        }

        if (search.Equals("t", StringComparison.OrdinalIgnoreCase)
            || search.Equals("tr", StringComparison.OrdinalIgnoreCase)
            || search.Equals("翻译", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return null;
    }

    /// <summary>
    /// Re-saves a legacy plaintext secret encrypted with DPAPI.
    /// Runs off the calling thread; the resulting settings.json change re-enters UpdateSettings.
    /// </summary>
    private static void MigrateSecretToProtected(string optionKey, string plainSecret)
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var patch = SnipSettingsPersister.OptionPatch.Text(optionKey, SecretProtector.Protect(plainSecret));
                if (SnipSettingsPersister.Persist([patch]))
                {
                    Log.Info($"Snip: migrated plaintext {optionKey} to DPAPI-protected storage.", typeof(Main));
                }
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip: {optionKey} migration failed: {ex.Message}", ex, typeof(Main));
            }
        });
    }

    /// <summary>
    /// Re-writes the protected form of an already-known plaintext secret so PowerToys saving an
    /// empty AdditionalOptions TextValue cannot clear settings.json.
    /// </summary>
    private static void EnsureProtectedSecretPersisted(string optionKey, string plainSecret)
    {
        if (string.IsNullOrEmpty(plainSecret))
        {
            return;
        }

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var patch = SnipSettingsPersister.OptionPatch.Text(optionKey, SecretProtector.Protect(plainSecret));
                SnipSettingsPersister.Persist([patch]);
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip: re-persist protected {optionKey} failed: {ex.Message}", ex, typeof(Main));
            }
        });
    }

    private Result CreateRegionCommand(string title, string subtitle)
    {
        return CreateCaptureCommand(title, subtitle, CaptureKind.Region);
    }

    private Result CreateCaptureCommand(string title, string subtitle, CaptureKind kind)
    {
        var iconName = kind switch
        {
            CaptureKind.Region => "Snip.Region",
            CaptureKind.ActiveWindow => "Snip.Window",
            CaptureKind.FullScreen => "Snip.Fullscreen",
            _ => "Snip",
        };
        return new Result
        {
            Title = title,
            SubTitle = subtitle,
            IcoPath = GetIconPath(iconName),
            QueryTextDisplay = title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                SnipController.Start(_settings, Notify, kind);
                return true;
            },
        };
    }

    private Result CreateTextTranslateCommand(string title, string subtitle, string? initialText, int score)
    {
        return new Result
        {
            Title = title,
            SubTitle = subtitle,
            IcoPath = GetIconPath("Snip.Translate"),
            Score = score,
            QueryTextDisplay = title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                SnipController.ShowTextTranslateWindow(_settings, initialText);
                return true;
            },
        };
    }

    private Result CreateSettingsCommand(string title, string subtitle)
    {
        return new Result
        {
            Title = title,
            SubTitle = subtitle,
            IcoPath = GetIconPath("Snip.Settings"),
            QueryTextDisplay = title,
            ContextData = SettingsContextTag,
            Action = _ =>
            {
                OpenSettingsWindow();
                return true;
            },
        };
    }

    public List<ContextMenuResult> LoadContextMenus(Result selectedResult)
    {
        if (selectedResult?.ContextData is not string tag || tag == SettingsContextTag)
        {
            return [];
        }

        return
        [
            new ContextMenuResult
            {
                PluginName = Name,
                Title = $"{Properties.Resources.cmd_settings_title} (Ctrl+Shift+S)",
                Glyph = "\uE713",
                FontFamily = "Segoe Fluent Icons, Segoe MDL2 Assets",
                AcceleratorKey = Key.S,
                AcceleratorModifiers = ModifierKeys.Control | ModifierKeys.Shift,
                Action = _ =>
                {
                    OpenSettingsWindow();
                    return true;
                },
            },
        ];
    }

    public void Init(PluginInitContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _context.API.ThemeChanged += OnThemeChanged;
        UpdateIconPath(_context.API.GetCurrentTheme());
        UiLanguageHelper.Apply(_settings.UiLanguage);
        SnipVerbose.ScrollLogging = _settings.VerboseScrollLogging;
        ApplyHotkeyRegistration();
        UpdateChecker.MaybeStart(_settings.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
        LocalTranslationApi.Apply(_settings);

        // Bootstrap the snip STA (dispatcher + DPI promotion + WPF Application)
        // and the WinRT capture D3D device after Run has settled, so the first
        // Alt+A skips both cold starts. Device prewarm runs off the STA thread
        // (plain thread-pool work, no Dispatcher affinity needed).
        var lifetimeToken = _lifetimeCts.Token;
        _startupTask = Task.Run(async () =>
        {
            try
            {
                await OcrAssetsDownloader.RecoverCacheAsync(lifetimeToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(8), lifetimeToken).ConfigureAwait(false);
                lock (_lifecycleLock)
                {
                    lifetimeToken.ThrowIfCancellationRequested();
                    SnipController.PrewarmUiThread();
                    Core.WinRtGraphicsCapture.PrewarmDevice();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip prewarm failed: {ex.Message}", typeof(Main));
            }
        });
    }

    public string GetTranslatedPluginTitle() => Properties.Resources.plugin_name;

    public string GetTranslatedPluginDescription() => Properties.Resources.plugin_description;

    private void OpenSettingsWindow()
    {
        UiLanguageHelper.Apply(_settings.UiLanguage);
        SnipController.ShowSettingsWindow(_settings, onSaved: () =>
        {
            UiLanguageHelper.Apply(_settings.UiLanguage);
            FirefoxNmtTranslatorCache.ConfigureIdleUnload(_settings.FirefoxNmtIdleUnloadMinutes);
            WeChatOcrService.ConfigureIdleRecycle(_settings.FirefoxNmtIdleUnloadMinutes);
            SnipVerbose.ScrollLogging = _settings.VerboseScrollLogging;
            ApplyHotkeyRegistration();
            UpdateChecker.MaybeStart(_settings.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
            LocalTranslationApi.Apply(_settings);
        });
    }

    private void ApplyHotkeyRegistration()
    {
        // Register on the dedicated STA UI thread so the message-only HWND has a pump.
        SnipController.InvokeOnUiThread(() =>
        {
            try
            {
                _hotkeyService ??= new GlobalHotkeyService();
                if (!_hotkeyService.TryRegister(
                        _settings.GlobalHotkey,
                        () => SnipController.Start(_settings, Notify),
                        out var error))
                {
                    Notify(Properties.Resources.hotkey_register_failed, error ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip hotkey register failed: {ex.Message}", ex, GetType());
                Notify(Properties.Resources.hotkey_register_failed, ex.Message);
            }
        });
    }

    public void ReloadData()
    {
        if (_context is null)
        {
            return;
        }

        UpdateIconPath(_context.API.GetCurrentTheme());
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _lifetimeCts.Cancel();
            }

            _ = DisposeLifetimeAsync();
            LocalTranslationApi.Stop();
            SnipSettingsPersister.FlushPending();
            TranslationMemory.Flush();

            if (_context != null && _context.API != null)
            {
                _context.API.ThemeChanged -= OnThemeChanged;
            }

            if (_hotkeyService != null)
            {
                var hotkey = _hotkeyService;
                _hotkeyService = null;
                try
                {
                    SnipController.InvokeOnUiThreadSync(() => hotkey.Dispose());
                }
                catch (Exception ex)
                {
                    Log.Exception($"Snip hotkey dispose failed: {ex.Message}", ex, GetType());
                    try
                    {
                        hotkey.Dispose();
                    }
                    catch (Exception inner)
                    {
                        Log.Exception($"Snip hotkey dispose fallback failed: {inner.Message}", inner, GetType());
                    }
                }
            }

            // After hotkey HwndSource is gone: shut down snip STA Application (if we
            // created one) + dispatcher. Does not call host Application.Shutdown.
            try
            {
                SnipController.ShutdownUiThread();
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip STA shutdown failed: {ex.Message}", ex, GetType());
            }

            // Release process-wide cached model weights if loaded; otherwise process exit cleans up.
            FirefoxNmtTranslatorCache.Unload();

            // Kill the warm WeChatOCR.exe child process started by the shared OCR component.
            WeChatOcrService.ShutdownOcr();

            // Release the PaddleOCR models held by the shared inference pipeline.
            SimdPaddleOcrService.ShutdownOcr();
        }
    }

    private async Task DisposeLifetimeAsync()
    {
        try
        {
            await _startupTask.ConfigureAwait(false);
        }
        finally
        {
            _lifetimeCts.Dispose();
        }
    }

    private void Notify(string message, string secondary)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        try
        {
            _context?.API.ShowNotification(message, secondary);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip notification failed: {ex.Message}", ex, GetType());
        }
    }

    private void OnThemeChanged(Theme oldtheme, Theme newTheme)
    {
        UpdateIconPath(newTheme);
    }

    private void UpdateIconPath(Theme theme)
    {
        _isLightTheme = theme == Theme.Light || theme == Theme.HighContrastWhite;
    }

    private string GetIconPath(string iconBaseName)
        => _isLightTheme
            ? $"Images/{iconBaseName}.light.png"
            : $"Images/{iconBaseName}.dark.png";
}
