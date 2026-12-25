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
    private readonly object _hotkeyLock = new();
    private readonly HotkeyFailureNotifier _hotkeyFailureNotifier = new();

    // Replaced on every Init (and captured by Dispose) so a Dispose -> Init
    // cycle never touches the previous, already-disposed source. Guarded by
    // _lifecycleLock; the startup task captures its own instance/token.
    private CancellationTokenSource _lifetimeCts = new();
    private Task _startupTask = Task.CompletedTask;

    // Written by Init, read by Query/Result.Action/Notify on host threads.
    private volatile PluginInitContext? _context;
    private volatile bool _isLightTheme = true;

    // Immutable snapshot: once published here an instance is never mutated
    // again. Writers (UpdateSettings, the settings window) build a fresh
    // instance and replace the reference wholesale, so readers on host /
    // hotkey / STA threads always see one consistent generation instead of
    // a torn mix of old and new fields. Sessions still Clone() the
    // snapshot they start from because they mutate their own copy
    // (recent colors, stroke state).
    private volatile SnipSettings _settings = new SnipSettings();

    // Created/disposed on the snip STA, read and cleared by Dispose.
    private volatile GlobalHotkeyService? _hotkeyService;

    // Last binding set handed to the STA for registration, guarded by
    // _hotkeyLock. UpdateSettings fires for unrelated changes too (every
    // capture persists LastSelection, which re-enters UpdateSettings), so
    // an unchanged set must not unregister/re-register all six hotkeys —
    // nor re-notify a persistent conflict. Cleared on Dispose so a
    // Dispose -> Init cycle registers afresh.
    private IReadOnlyDictionary<HotkeyAction, string>? _registeredHotkeyBindings;

    // One-shot legacy screenshot-history default migration, run on the
    // first UpdateSettings (see Main.Settings.cs).
    private int _historyMigrationDone;

    // Test seam: when set, the history-default migration reads/writes this
    // settings file instead of the real PowerToys settings.json, so unit
    // tests never depend on (or mutate) the developer machine's settings.
    internal static string? HistorySettingsPathOverrideForTests { get; set; }

    // Test seam: unit tests must never register real global hotkeys (they
    // would steal the developer/CI machine's combinations and flake on
    // conflicts with whatever else is running). MainTests sets this.
    internal static bool DisableHotkeyRegistrationForTests { get; set; }

    // Read by Query/Result.Action/hotkey callbacks on arbitrary threads.
    private volatile bool _disposed;

    // Guarded by _lifecycleLock: true while OnThemeChanged is subscribed to
    // _context.API.ThemeChanged, so re-Init does not subscribe twice.
    private bool _themeSubscribed;

    public string Name => Properties.Resources.plugin_name;

    public string Description => Properties.Resources.plugin_description;

    // Required by PowerToys Run (Wox.Plugin.PluginPair reflects Main.PluginID
    // and refuses to load the plugin if missing or mismatched with plugin.json).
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

        // Inline image-edit keywords: "snip paste" / "snip clipboard" edits the
        // clipboard image, "snip open <path>" edits that file (bare "open"
        // shows the file dialog). Chinese aliases mirror the translate ones.
        if (IsClipboardEditKeyword(search))
        {
            return [CreateClipboardEditCommand(score: 100)];
        }

        if (IsHistoryKeyword(search))
        {
            return [CreateHistoryCommand(score: 100)];
        }

        if (IsRepeatKeyword(search))
        {
            return [CreateRepeatCommand(score: 100)];
        }

        if (IsPinsKeyword(search))
        {
            return [CreateTogglePinsCommand(score: 100)];
        }

        string? openPath = ExtractInlineOpenPath(search);
        if (openPath != null)
        {
            return [CreateOpenFileCommand(openPath, score: 100)];
        }

        var commands = new List<Command>
        {
            new(
                CreateRegionCommand(
                    Properties.Resources.cmd_region_title,
                    Properties.Resources.cmd_region_subtitle),
                ["region", "区域", "截屏", "截图", "ocr", "gif", "文字识别", "识别文字", "录制", "动图"]),
            new(
                CreateCaptureCommand(
                    Properties.Resources.cmd_window_title,
                    Properties.Resources.cmd_window_subtitle,
                    CaptureKind.ActiveWindow),
                ["window", "窗口"]),
            new(
                CreateCaptureCommand(
                    Properties.Resources.cmd_fullscreen_title,
                    Properties.Resources.cmd_fullscreen_subtitle,
                    CaptureKind.FullScreen),
                ["fullscreen", "full screen", "全屏"]),
            new(CreateRepeatCommand(score: 0), ["repeat", "last selection", "重复", "上次选区"]),
            new(
                CreateTextTranslateCommand(
                    Properties.Resources.cmd_text_translate_title,
                    Properties.Resources.cmd_text_translate_subtitle,
                    initialText: null,
                    score: 0),
                ["translate", "翻译", "文本"]),
            new(CreateHistoryCommand(score: 0), ["history", "recent", "历史", "记录", "最近"]),
            new(CreateClipboardEditCommand(score: 0), ["clipboard", "paste", "edit", "ocr", "剪贴板", "粘贴", "编辑", "文字识别"]),
            new(CreateOpenFileCommand(path: null, score: 0), ["open", "file", "image", "edit", "打开", "文件", "图片", "编辑"]),
            new(
                CreateSettingsCommand(
                    Properties.Resources.cmd_settings_title,
                    Properties.Resources.cmd_settings_subtitle),
                ["settings", "设置"]),
        };

        if (string.IsNullOrEmpty(search))
        {
            return commands.Select(c => c.Result).ToList();
        }

        // Match title/subtitle in the UI language plus hidden keywords, so
        // e.g. "history"/"paste" still work when the UI is Chinese (and the
        // Chinese keywords work when the UI is English).
        return commands
            .Where(c => c.Result.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || (c.Result.SubTitle?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                        || c.Keywords.Any(k => k.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Result)
            .ToList();
    }

    /// <summary>A Run result plus hidden search keywords (both UI languages).</summary>
    private sealed record Command(Result Result, string[] Keywords);

    private static bool IsHistoryKeyword(string search)
        => search.Equals("history", StringComparison.OrdinalIgnoreCase)
            || search.Equals("历史", StringComparison.Ordinal)
            || search.Equals("历史记录", StringComparison.Ordinal);

    private static bool IsRepeatKeyword(string search)
        => search.Equals("repeat", StringComparison.OrdinalIgnoreCase)
            || search.Equals("重复", StringComparison.Ordinal)
            || search.Equals("重复上次选区", StringComparison.Ordinal);

    private static bool IsClipboardEditKeyword(string search)
        => search.Equals("paste", StringComparison.OrdinalIgnoreCase)
            || search.Equals("clipboard", StringComparison.OrdinalIgnoreCase)
            || search.Equals("剪贴板", StringComparison.Ordinal);

    private static bool IsPinsKeyword(string search)
        => search.Equals("pins", StringComparison.OrdinalIgnoreCase)
            || search.Equals("贴图", StringComparison.Ordinal);

    private Result CreateTogglePinsCommand(int score)
    {
        bool hasHidden = PinImageWindow.HiddenPinCount > 0;
        return new Result
        {
            Title = hasHidden
                ? Properties.Resources.cmd_pins_restore_title
                : Properties.Resources.cmd_pins_hide_title,
            SubTitle = hasHidden
                ? Properties.Resources.cmd_pins_restore_subtitle.Replace(
                    "{0}",
                    PinImageWindow.HiddenPinCount.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    StringComparison.Ordinal)
                : Properties.Resources.cmd_pins_hide_subtitle,
            IcoPath = GetIconPath("Snip"),
            Score = score,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                if (!_disposed)
                {
                    PinImageWindow.ToggleAllPinsVisibility();
                }

                return true;
            },
        };
    }

    /// <summary>
    /// Extracts the path from <c>open &lt;path&gt;</c> / <c>打开 &lt;path&gt;</c>.
    /// Returns the (possibly empty) path argument, or null when the search is
    /// not an open-file command. Bare <c>open</c> yields an empty path, which
    /// the command turns into a file dialog.
    /// </summary>
    private static string? ExtractInlineOpenPath(string search)
    {
        if (search.Equals("open", StringComparison.OrdinalIgnoreCase)
            || search.Equals("打开", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        string[] prefixes = ["open ", "打开 "];
        foreach (string prefix in prefixes)
        {
            if (search.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return search[prefix.Length..].Trim();
            }
        }

        return null;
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

    private Result CreateHistoryCommand(int score)
    {
        return new Result
        {
            Title = Properties.Resources.cmd_history_title,
            SubTitle = Properties.Resources.cmd_history_subtitle,
            IcoPath = GetIconPath("Snip"),
            Score = score,
            QueryTextDisplay = Properties.Resources.cmd_history_title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                if (!_disposed)
                {
                    SnipController.ShowHistoryWindow(_settings.Clone(), Notify);
                }

                return true;
            },
        };
    }

    private Result CreateRepeatCommand(int score)
    {
        return new Result
        {
            Title = Properties.Resources.cmd_repeat_title,
            SubTitle = Properties.Resources.cmd_repeat_subtitle,
            IcoPath = GetIconPath("Snip.Region"),
            Score = score,
            QueryTextDisplay = Properties.Resources.cmd_repeat_title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                if (!_disposed)
                {
                    SnipController.StartRepeatLastSelection(_settings.Clone(), Notify);
                }

                return true;
            },
        };
    }

    private Result CreateClipboardEditCommand(int score)
    {
        return new Result
        {
            Title = Properties.Resources.cmd_clipboard_title,
            SubTitle = Properties.Resources.cmd_clipboard_subtitle,
            IcoPath = GetIconPath("Snip"),
            Score = score,
            QueryTextDisplay = Properties.Resources.cmd_clipboard_title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                if (!_disposed)
                {
                    SnipController.StartClipboardImageEdit(_settings.Clone(), Notify);
                }

                return true;
            },
        };
    }

    private Result CreateOpenFileCommand(string? path, int score)
    {
        string? normalized = ImageFileLoader.NormalizePathArgument(path);
        return new Result
        {
            Title = normalized == null
                ? Properties.Resources.cmd_open_file_title
                : $"{Properties.Resources.cmd_open_file_title} {normalized}",
            SubTitle = Properties.Resources.cmd_open_file_subtitle,
            IcoPath = GetIconPath("Snip"),
            Score = score,
            QueryTextDisplay = Properties.Resources.cmd_open_file_title,
            ContextData = ActionContextTag,
            Action = _ =>
            {
                if (!_disposed)
                {
                    SnipController.StartImageFileEdit(_settings.Clone(), Notify, normalized);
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
        var snapshot = _settings;
        UiLanguageHelper.Apply(snapshot.UiLanguage);
        SnipVerbose.ScrollLogging = snapshot.VerboseScrollLogging;
        ApplyHotkeyRegistration(snapshot);
        UpdateChecker.MaybeStart(snapshot.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
        LocalTranslationApi.Apply(snapshot);

        // Bootstrap the snip STA (dispatcher + DPI promotion + WPF Application)
        // and the WinRT capture D3D device after Run has settled, so the first
        // Alt+A skips both cold starts. Device prewarm runs off the STA thread
        // (plain thread-pool work, no Dispatcher affinity needed).
        var lifetimeToken = lifetimeCts.Token;
        var startupTask = Task.Run(async () =>
        {
            try
            {
                // One-time removal of the legacy downloaded OCR component
                // cache; PaddleOCR needs no downloaded assets. Best-effort
                // and already on this background startup task.
                SnipSettingsPersister.CleanupLegacyOcrAssets();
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

        var snapshot = _settings;
        UiLanguageHelper.Apply(snapshot.UiLanguage);

        // The window drafts from this snapshot; on Apply/Save it hands back
        // a fresh instance, which is published wholesale (the hidden
        // editor-owned options are re-taken from the then-current snapshot
        // so a long-open window cannot roll back colors picked or a
        // selection captured since). Nothing mutates a published snapshot.
        SnipController.ShowSettingsWindow(
            snapshot,
            onSaved: applied =>
            {
                // The dialog may outlive a Dispose; do not resurrect the
                // hotkey service / snip STA / local API from a stale save.
                if (_disposed)
                {
                    return;
                }

                SnipSettings next;
                lock (_settingsPublishLock)
                {
                    next = applied.Clone();
                    var current = _settings;
                    next.RecentColors = current.RecentColors;
                    next.LastSelection = current.LastSelection;
                    next.LastStrokeColorHex = current.LastStrokeColorHex;
                    next.LastStrokeWidth = current.LastStrokeWidth;
                    _settings = next;
                }

                UiLanguageHelper.Apply(next.UiLanguage);
                FirefoxNmtTranslatorCache.ConfigureIdleUnload(next.FirefoxNmtIdleUnloadMinutes);
                SnipVerbose.ScrollLogging = next.VerboseScrollLogging;
                ApplyHotkeyRegistration(next);
                UpdateChecker.MaybeStart(next.CheckForUpdates, UpdateChecker.DefaultReleasesApi, Notify);
                LocalTranslationApi.TryApplyUnlessStopped(next);
            },
            currentSettings: () => _settings);
    }

    private void ApplyHotkeyRegistration(SnipSettings? snapshot = null)
    {
        if (_disposed || DisableHotkeyRegistrationForTests)
        {
            return;
        }

        // Bindings come from one immutable snapshot, so the cached set
        // compared below can never be a torn mix of two generations.
        // Press callbacks clone the then-current snapshot at press time.
        var bindings = HotkeyBindings.FromSettings(snapshot ?? _settings);
        lock (_hotkeyLock)
        {
            if (HotkeyBindings.AreEqual(_registeredHotkeyBindings, bindings))
            {
                return;
            }

            // Optimistic commit: concurrent UpdateSettings calls with the
            // same set coalesce into this one dispatch. Rolled back below
            // if the dispatch itself fails, so the next update retries.
            _registeredHotkeyBindings = bindings;
        }

        try
        {
            // Register on the dedicated STA UI thread so the message-only HWND has a pump.
            SnipController.InvokeOnUiThread(() =>
            {
                // Queued before a Dispose: registering now would leak a hotkey
                // service (and possibly a fresh STA) past shutdown.
                if (_disposed)
                {
                    lock (_hotkeyLock)
                    {
                        _registeredHotkeyBindings = null;
                    }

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

                    // Per-action registration: format/duplicate problems and
                    // combinations owned by other apps (undetectable until
                    // RegisterHotKey runs) fail only their own action.
                    var failures = hotkeyService.TryRegisterAll(
                        bindings,
                        action => () => OnHotkeyAction(action));
                    var freshFailures = _hotkeyFailureNotifier.FilterNew(failures);
                    if (freshFailures.Count > 0)
                    {
                        Notify(
                            Properties.Resources.hotkey_register_failed,
                            string.Join(
                                "\n",
                                freshFailures.Select(f =>
                                    $"{HotkeyBindings.Label(f.Action)} ({f.Hotkey}): {f.Error}")));
                    }
                }
                catch (Exception ex)
                {
                    Log.Exception($"Snip hotkey register failed: {ex.Message}", ex, GetType());
                    lock (_hotkeyLock)
                    {
                        // Registration did not complete: forget the cached
                        // set so the next UpdateSettings retries instead of
                        // assuming these bindings are live.
                        _registeredHotkeyBindings = null;
                    }

                    if (_hotkeyFailureNotifier.ShouldReportBatchError(ex.Message))
                    {
                        Notify(Properties.Resources.hotkey_register_failed, ex.Message);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            // EnsureUiDispatcher timeout / dispatcher already shut down: do not
            // let STA bootstrap failure bubble into Init/UpdateSettings.
            Log.Exception($"Snip hotkey register dispatch failed: {ex.Message}", ex, GetType());
            lock (_hotkeyLock)
            {
                _registeredHotkeyBindings = null;
            }

            if (_hotkeyFailureNotifier.ShouldReportBatchError(ex.Message))
            {
                Notify(Properties.Resources.hotkey_register_failed, ex.Message);
            }
        }
    }

    /// <summary>Dispatches one global-hotkey press to its action.</summary>
    private void OnHotkeyAction(HotkeyAction action)
    {
        if (_disposed)
        {
            return;
        }

        var settings = _settings.Clone();
        switch (action)
        {
            case HotkeyAction.FullScreen:
                SnipController.Start(settings, Notify, CaptureKind.FullScreen);
                break;
            case HotkeyAction.ActiveWindow:
                SnipController.Start(settings, Notify, CaptureKind.ActiveWindow);
                break;
            case HotkeyAction.History:
                SnipController.ShowHistoryWindow(settings, Notify);
                break;
            case HotkeyAction.ClipboardEdit:
                SnipController.StartClipboardImageEdit(settings, Notify);
                break;
            case HotkeyAction.RepeatLastSelection:
                SnipController.StartRepeatLastSelection(settings, Notify);
                break;
            default:
                SnipController.Start(settings, Notify, CaptureKind.Region);
                break;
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
            lock (_hotkeyLock)
            {
                _registeredHotkeyBindings = null;
            }

            _hotkeyFailureNotifier.Reset();
            SafeFireAndForget.Run(
                () => DisposeLifetimeAsync(lifetimeCts, startupTask),
                "Main.DisposeLifetimeAsync",
                typeof(Main));

            // Each teardown step is isolated: one throwing (a stuck API
            // stop, a flush IO error) must not skip the rest or escape
            // into the host.
            TryTeardown("local API stop", LocalTranslationApi.Stop);
            TryTeardown("settings flush", SnipSettingsPersister.FlushPending);
            TryTeardown("translation memory flush", TranslationMemory.Flush);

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
            TryTeardown("Firefox NMT unload", FirefoxNmtTranslatorCache.Unload);

            // Release the PaddleOCR models held by the shared inference pipeline.
            TryTeardown("PaddleOCR shutdown", SimdPaddleOcrService.ShutdownOcr);
        }
    }

    private void TryTeardown(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip teardown step '{name}' failed: {ex.Message}", ex, GetType());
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
