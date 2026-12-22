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

    private readonly object _lifecycleLock = new();

    // Replaced on every Init (and captured by Dispose) so a Dispose -> Init
    // cycle never touches the previous, already-disposed source. Guarded by
    // _lifecycleLock; the startup task captures its own instance/token.
    private CancellationTokenSource _lifetimeCts = new();
    private Task _startupTask = Task.CompletedTask;

    // Written by Init, read by Query/Result.Action/Notify on host threads.
    private volatile PluginInitContext? _context;
    private volatile bool _isLightTheme = true;
    private SnipSettings _settings = new SnipSettings();

    // Created/disposed on the snip STA, read and cleared by Dispose.
    private volatile GlobalHotkeyService? _hotkeyService;

    // Read by Query/Result.Action/hotkey callbacks on arbitrary threads.
    private volatile bool _disposed;

    // Guarded by _lifecycleLock: true while OnThemeChanged is subscribed to
    // _context.API.ThemeChanged, so re-Init does not subscribe twice.
    private bool _themeSubscribed;

    public string Name => Properties.Resources.plugin_name;

    public string Description => Properties.Resources.plugin_description;

    public static string PluginID => "7667E8C5E74948F7B2D6B5E7CED60783";

    public List<Result> Query(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (_disposed)
        {
            return [];
        }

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
        SafeFireAndForget.Run(
            () => Task.Run(() =>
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
            }),
            "Main.MigrateSecretToProtected",
            typeof(Main));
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

        SafeFireAndForget.Run(
            () => Task.Run(() =>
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
            }),
            "Main.EnsureProtectedSecretPersisted",
            typeof(Main));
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
                if (!_disposed)
                {
                    // Snapshot: the session runs on the snip STA while
                    // UpdateSettings may rewrite _settings field-by-field here.
                    SnipController.Start(_settings.Clone(), Notify, kind);
                }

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
                if (!_disposed)
                {
                    // Snapshot: the window is long-lived on another dispatcher.
                    SnipController.ShowTextTranslateWindow(_settings.Clone(), initialText);
                }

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
                if (!_disposed)
                {
                    OpenSettingsWindow();
                }

                return true;
            },
        };
    }

    public List<ContextMenuResult> LoadContextMenus(Result selectedResult)
    {
        if (_disposed || selectedResult?.ContextData is not string tag || tag == SettingsContextTag)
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
                    if (!_disposed)
                    {
                        OpenSettingsWindow();
                    }

                    return true;
                },
            },
        ];
    }

    public void Init(PluginInitContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Re-entrant: after Dispose the previous lifetime source is cancelled
        // and disposed, so every Init installs a fresh one and retires the
        // previous startup task instead of touching its Token. ThemeChanged is
        // subscribed at most once per context. Subscribing under the lock
        // serializes with Dispose's unsubscribe; the handler itself only sets
        // a volatile flag and never takes this lock.
        CancellationTokenSource previousCts;
        Task previousStartupTask;
        CancellationTokenSource lifetimeCts;
        lock (_lifecycleLock)
        {
            previousCts = _lifetimeCts;
            previousStartupTask = _startupTask;
            lifetimeCts = new CancellationTokenSource();
            _lifetimeCts = lifetimeCts;
            _startupTask = Task.CompletedTask;
            _disposed = false;

            if (_themeSubscribed && !ReferenceEquals(_context, context))
            {
                if (_context?.API != null)
                {
                    _context.API.ThemeChanged -= OnThemeChanged;
                }

                _themeSubscribed = false;
            }

            _context = context;
            if (!_themeSubscribed)
            {
                context.API.ThemeChanged += OnThemeChanged;
                _themeSubscribed = true;
            }
        }

        SafeFireAndForget.Run(
            () => DisposeLifetimeAsync(previousCts, previousStartupTask),
            "Main.DisposeLifetimeAsync (previous Init)",
            typeof(Main));

        UpdateIconPath(context.API.GetCurrentTheme());
        UiLanguageHelper.Apply(_settings.UiLanguage);
        SnipVerbose.ScrollLogging = _settings.VerboseScrollLogging;
        ApplyHotkeyRegistration();
        UpdateChecker.MaybeStart(_settings.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
        LocalTranslationApi.Apply(_settings);

        // Bootstrap the snip STA (dispatcher + DPI promotion + WPF Application)
        // and the WinRT capture D3D device after Run has settled, so the first
        // Alt+A skips both cold starts. Device prewarm runs off the STA thread
        // (plain thread-pool work, no Dispatcher affinity needed).
        var lifetimeToken = lifetimeCts.Token;
        var startupTask = Task.Run(async () =>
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

        lock (_lifecycleLock)
        {
            // A concurrent Dispose/re-Init may already have installed a newer
            // lifetime; only publish this task if it is still the current one.
            if (ReferenceEquals(_lifetimeCts, lifetimeCts))
            {
                _startupTask = startupTask;
            }
        }
    }

    public string GetTranslatedPluginTitle() => Properties.Resources.plugin_name;

    public string GetTranslatedPluginDescription() => Properties.Resources.plugin_description;

    private void OpenSettingsWindow()
    {
        if (_disposed)
        {
            return;
        }

        UiLanguageHelper.Apply(_settings.UiLanguage);

        // Deliberately the live instance, not a Clone() snapshot: the settings
        // window clones it into a draft and CopyFrom()s the draft back into
        // this object on Apply/Save, which is how onSaved below (and the rest
        // of the plugin) sees the new values. A snapshot would silently drop
        // Apply until PowerToys re-entered UpdateSettings from settings.json.
        SnipController.ShowSettingsWindow(_settings, onSaved: () =>
        {
            // The dialog may outlive a Dispose; do not resurrect the hotkey
            // service / snip STA / local API from a stale save.
            if (_disposed)
            {
                return;
            }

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
        if (_disposed)
        {
            return;
        }

        // Snapshot the hotkey string for the STA closure; the press callback
        // clones again at press time so it always uses current settings.
        var settings = _settings.Clone();
        try
        {
            // Register on the dedicated STA UI thread so the message-only HWND has a pump.
            SnipController.InvokeOnUiThread(() =>
            {
                // Queued before a Dispose: registering now would leak a hotkey
                // service (and possibly a fresh STA) past shutdown.
                if (_disposed)
                {
                    return;
                }

                try
                {
                    var hotkeyService = _hotkeyService;
                    if (hotkeyService == null)
                    {
                        hotkeyService = new GlobalHotkeyService();
                        _hotkeyService = hotkeyService;
                    }

                    if (!hotkeyService.TryRegister(
                            settings.GlobalHotkey,
                            () =>
                            {
                                if (!_disposed)
                                {
                                    SnipController.Start(_settings.Clone(), Notify);
                                }
                            },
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
        catch (Exception ex)
        {
            // EnsureUiDispatcher timeout / dispatcher already shut down: do not
            // let STA bootstrap failure bubble into Init/UpdateSettings.
            Log.Exception($"Snip hotkey register dispatch failed: {ex.Message}", ex, GetType());
            Notify(Properties.Resources.hotkey_register_failed, ex.Message);
        }
    }

    public void ReloadData()
    {
        var context = _context;
        if (_disposed || context is null)
        {
            return;
        }

        UpdateIconPath(context.API.GetCurrentTheme());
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
            CancellationTokenSource lifetimeCts;
            Task startupTask;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                // Capture this generation: a later Init installs a fresh
                // source/task, and the async retirement below must only ever
                // cancel/dispose the captured pair.
                lifetimeCts = _lifetimeCts;
                startupTask = _startupTask;

                if (_themeSubscribed && _context?.API != null)
                {
                    _context.API.ThemeChanged -= OnThemeChanged;
                }

                _themeSubscribed = false;
            }

            // DisposeLifetimeAsync cancels synchronously before its first
            // await, so the startup task observes cancellation immediately.
            SafeFireAndForget.Run(
                () => DisposeLifetimeAsync(lifetimeCts, startupTask),
                "Main.DisposeLifetimeAsync",
                typeof(Main));
            LocalTranslationApi.Stop();
            SnipSettingsPersister.FlushPending();
            TranslationMemory.Flush();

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

    private static async Task DisposeLifetimeAsync(CancellationTokenSource lifetimeCts, Task startupTask)
    {
        try
        {
            lifetimeCts.Cancel();
        }
        catch (Exception ex)
        {
            // A cancellation callback throwing must not skip awaiting the
            // startup task or disposing the source.
            Log.Exception($"Snip lifetime cancel failed: {ex.Message}", ex, typeof(Main));
        }

        try
        {
            await startupTask.ConfigureAwait(false);
        }
        finally
        {
            lifetimeCts.Dispose();
        }
    }

    private void Notify(string message, string secondary)
    {
        if (_disposed || string.IsNullOrEmpty(message))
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
        // An event already in flight while Dispose unsubscribed.
        if (!_disposed)
        {
            UpdateIconPath(newTheme);
        }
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
