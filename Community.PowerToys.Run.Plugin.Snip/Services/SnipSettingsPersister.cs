// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Patches this plugin's <c>AdditionalOptions</c> inside PowerToys Run
/// <c>settings.json</c> so the custom settings window stays in sync with the
/// PowerToys Settings page after restart.
/// </summary>
internal static class SnipSettingsPersister
{
    public const string PluginId = "7667E8C5E74948F7B2D6B5E7CED60783";

    /// <summary>AdditionalOptions key for <see cref="SnipSettings.HistoryEnabled"/>.</summary>
    public const string HistoryEnabledKey = "HistoryEnabled";

    /// <summary>
    /// Hidden AdditionalOptions key marking that the screenshot-history
    /// default migration (<see cref="MigrateLegacyHistoryDefault"/>) has run
    /// and any persisted <see cref="HistoryEnabledKey"/> value from then on
    /// is an explicit user choice. Written alongside every settings-window
    /// save and by the migration itself; never shown in the UI. If the host
    /// drops unknown option keys when it rewrites settings.json, the
    /// migration simply re-runs and re-derives the same decision from the
    /// persisted value plus whether history entries exist.
    /// </summary>
    internal const string HistoryOptInVersionKey = "HistoryOptInVersion";

    /// <summary>Current <see cref="HistoryOptInVersionKey"/> value.</summary>
    internal const int CurrentHistoryOptInVersion = 2;

    private static readonly object WriteSync = new();
    private static readonly object QueueSync = new();
    private static readonly Dictionary<string, Dictionary<string, OptionPatch>> Pending = new(StringComparer.OrdinalIgnoreCase);

    // Timer-thread callback must never throw into the host: FlushPending
    // guards its IO, but even the logging/queue plumbing gets a last-resort
    // guard here (same pattern as TranslationMemory.RunFlushGuarded).
    private static readonly Timer SaveTimer = new(
        static _ =>
        {
            try
            {
                FlushPending();
            }
            catch (Exception ex)
            {
                try
                {
                    Log.Exception($"Snip settings flush failed: {ex.Message}", ex, typeof(SnipSettingsPersister));
                }
                catch
                {
                    // Logging itself failed; nothing safe left to do.
                }
            }
        },
        null,
        Timeout.Infinite,
        Timeout.Infinite);

    // Consecutive failed flushes per path, so a permanently unwritable
    // settings.json retries a bounded number of times instead of either
    // never (patches silently stranded until the next schedule) or
    // forever (log spam). A fresh SchedulePersist resets the count.
    private static readonly Dictionary<string, int> FlushRetries = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxFlushRetries = 12;

    private static int _legacyOcrCleanupStarted;

    /// <summary>Coalesces frequent UI patches; the latest value for each key wins.</summary>
    public static void SchedulePersist(IEnumerable<OptionPatch> patches, string? settingsFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        var list = patches as List<OptionPatch> ?? new List<OptionPatch>(patches);
        InvalidateHistoryIfDisabling(list, settingsFilePath);
        string path = settingsFilePath ?? PowerToysRunSettingsPath;
        lock (QueueSync)
        {
            if (!Pending.TryGetValue(path, out var values))
            {
                values = new Dictionary<string, OptionPatch>(StringComparer.Ordinal);
                Pending[path] = values;
            }

            foreach (var patch in list)
            {
                values[patch.Key] = patch;
            }

            FlushRetries.Remove(path);
            SaveTimer.Change(250, Timeout.Infinite);
        }
    }

    public static void FlushPending()
    {
        lock (WriteSync)
        {
            KeyValuePair<string, Dictionary<string, OptionPatch>>[] batches;
            lock (QueueSync)
            {
                batches = Pending.ToArray();
                Pending.Clear();
            }

            foreach (var batch in batches)
            {
                // This batch is older than anything queued after the snapshot.
                // Leave newer values pending so a later flush cannot be overwritten
                // by this batch's values during the merge used for explicit saves.
                if (!WritePatches(batch.Value.Values, batch.Key, allowRecovery: false))
                {
                    RestorePending(batch.Key, batch.Value);
                }
                else
                {
                    lock (QueueSync)
                    {
                        FlushRetries.Remove(batch.Key);
                    }
                }
            }
        }
    }

    public enum OptionValueKind
    {
        Text,
        Bool,
        Number,
        ComboBox,
    }

    /// <summary>One AdditionalOptions field to upsert.</summary>
    public readonly struct OptionPatch
    {
        public OptionPatch(string key, OptionValueKind kind, string? textValue = null, bool? boolValue = null, double? numberValue = null, int? comboBoxValue = null)
        {
            Key = key;
            Kind = kind;
            TextValue = textValue;
            BoolValue = boolValue;
            NumberValue = numberValue;
            ComboBoxValue = comboBoxValue;
        }

        public string Key { get; }

        public OptionValueKind Kind { get; }

        public string? TextValue { get; }

        public bool? BoolValue { get; }

        public double? NumberValue { get; }

        public int? ComboBoxValue { get; }

        public static OptionPatch Text(string key, string value)
            => new OptionPatch(key, OptionValueKind.Text, textValue: value ?? string.Empty);

        public static OptionPatch Bool(string key, bool value)
            => new OptionPatch(key, OptionValueKind.Bool, boolValue: value);

        public static OptionPatch Number(string key, double value)
            => new OptionPatch(key, OptionValueKind.Number, numberValue: value);

        public static OptionPatch ComboBox(string key, int value)
            => new OptionPatch(key, OptionValueKind.ComboBox, comboBoxValue: value);
    }

    public static string PowerToysRunSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft",
        "PowerToys",
        "PowerToys Run",
        "settings.json");

    /// <summary>
    /// LocalAppData cache that held the downloaded legacy OCR component
    /// (<c>%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\wco_data</c>).
    /// Only referenced now to delete it; PaddleOCR ships embedded models.
    /// </summary>
    public static string LegacyOcrCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PowerToys",
        "RunPlugins",
        "Community.PowerToys.Run.Plugin.Snip",
        "wco_data");

    /// <summary>
    /// One-time, best-effort removal of the legacy OCR component cache
    /// (<see cref="LegacyOcrCacheDirectory"/> plus its staging / interrupted
    /// download siblings) left behind by versions that downloaded it.
    /// Runs at most once per process for the default path; when the cache is
    /// already gone this is a single existence check. Failures (e.g. a
    /// still-running legacy OCR process locking files) are logged and never
    /// block startup — the next launch retries because the directory remains.
    /// Callers must run this off the UI thread.
    /// </summary>
    public static void CleanupLegacyOcrAssets(string? cacheDirectory = null)
    {
        if (cacheDirectory == null
            && Interlocked.Exchange(ref _legacyOcrCleanupStarted, 1) != 0)
        {
            return;
        }

        string directory = cacheDirectory ?? LegacyOcrCacheDirectory;
        try
        {
            TryDeleteDirectory(directory);
            TryDeleteDirectory(directory + ".staging");
            TryDelete(directory + ".staging.ready");

            string? parent = Path.GetDirectoryName(directory);
            if (parent != null && Directory.Exists(parent))
            {
                string pattern = Path.GetFileName(directory) + ".wechatocr-*.nupkg.downloading";
                foreach (string leftover in Directory.EnumerateFiles(parent, pattern))
                {
                    TryDelete(leftover);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip legacy OCR asset cleanup failed: {ex.Message}", typeof(SnipSettingsPersister));
        }
    }

    /// <summary>
    /// Writes all <paramref name="patches"/> into the plugin's AdditionalOptions.
    /// </summary>
    /// <returns>True when the PowerToys settings.json patch succeeded.</returns>
    public static bool Persist(IEnumerable<OptionPatch> patches, string? settingsFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        var list = patches as List<OptionPatch> ?? new List<OptionPatch>(patches);
        if (list.Count == 0)
        {
            return false;
        }

        InvalidateHistoryIfDisabling(list, settingsFilePath);
        lock (WriteSync)
        {
            return TryPatchPowerToysRunSettings(list, settingsFilePath ?? PowerToysRunSettingsPath);
        }
    }

    /// <summary>
    /// Maps a legacy persisted <see cref="SnipSettings.OcrEngine"/> value
    /// (Auto / WeChat / Windows, from before PaddleOCR became the only
    /// engine) to <see cref="OcrEngineKind.SimdPaddle"/>. Returns true when
    /// the value changed. Safe to call on every settings load / save.
    /// </summary>
    public static bool MigrateLegacyOcrEngine(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.OcrEngine == OcrEngineKind.SimdPaddle)
        {
            return false;
        }

        settings.OcrEngine = OcrEngineKind.SimdPaddle;
        return true;
    }

    /// <summary>
    /// Pure screenshot-history default decision. History is opt-in
    /// (default off), but older versions defaulted it on and wrote that
    /// default into settings.json on every settings-window save
    /// (<see cref="BuildPatchesFromSettings"/> patches every field) — and
    /// the PowerToys Settings page likewise persists the then-current
    /// value — so a legacy persisted <c>true</c> cannot be distinguished
    /// from an explicit opt-in. Privacy-safe resolution: keep history on
    /// only when the migration already ran (the persisted value is then an
    /// explicit choice) or when history entries already exist (the user is
    /// actually using it; turning it off would surprise them and the data
    /// is already on disk). A legacy <c>true</c> with no entries, a legacy
    /// <c>false</c>, and a missing key (fresh install / pre-history
    /// version) all resolve to off. The cost: a user who explicitly
    /// enabled history under the old version but never recorded anything
    /// (or cleared it) must enable it again once; the migration marker
    /// then makes that choice stick.
    /// </summary>
    internal static bool ResolveHistoryEnabled(
        bool? persistedEnabled,
        bool migrationDone,
        bool hasExistingEntries)
        => persistedEnabled == true && (migrationDone || hasExistingEntries);

    /// <summary>What settings.json currently says about screenshot history.</summary>
    internal readonly record struct PersistedHistoryState(
        bool PluginEntryFound,
        bool? Enabled,
        bool MigrationDone);

    /// <summary>
    /// Reads the persisted <see cref="HistoryEnabledKey"/> value and
    /// migration marker directly from settings.json (key presence matters:
    /// absent = never set). Best-effort — a missing/unreadable file or a
    /// plugin entry the host has not written yet reports
    /// <see cref="PersistedHistoryState.PluginEntryFound"/> = false.
    /// </summary>
    internal static PersistedHistoryState ReadPersistedHistoryState(string settingsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                return new PersistedHistoryState(false, null, false);
            }

            var root = ReadSettingsText(settingsFilePath) is { } text ? TryParseRoot(text) : null;
            var plugins = root == null ? null : FindArray(root, "plugins", "Plugins");
            if (plugins == null)
            {
                return new PersistedHistoryState(false, null, false);
            }

            JsonObject? pluginObj = null;
            foreach (var node in plugins)
            {
                if (node is JsonObject po
                    && string.Equals(GetString(po, "id", "Id"), PluginId, StringComparison.OrdinalIgnoreCase))
                {
                    pluginObj = po;
                    break;
                }
            }

            if (pluginObj == null)
            {
                return new PersistedHistoryState(false, null, false);
            }

            bool? enabled = null;
            bool migrationDone = false;
            var options = FindArray(pluginObj, "additionalOptions", "AdditionalOptions");
            if (options != null)
            {
                foreach (var node in options)
                {
                    if (node is not JsonObject opt)
                    {
                        continue;
                    }

                    string? key = GetString(opt, "key", "Key");
                    if (string.Equals(key, HistoryEnabledKey, StringComparison.Ordinal))
                    {
                        // First occurrence wins, matching the main settings
                        // reader; duplicate keys are removed on next write.
                        enabled ??= GetBool(opt, "value", "Value");
                    }
                    else if (string.Equals(key, HistoryOptInVersionKey, StringComparison.Ordinal)
                        && !migrationDone)
                    {
                        // First usable marker wins, like HistoryEnabled
                        // above: a later duplicate (hand-edited file) must
                        // not un-decide a migration already recorded.
                        migrationDone = GetNumber(opt, "numberValue", "NumberValue")
                            is { } version && version >= CurrentHistoryOptInVersion;
                    }
                }
            }

            return new PersistedHistoryState(true, enabled, migrationDone);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"Snip history settings state unreadable: {ex.Message}", typeof(SnipSettingsPersister));
            return new PersistedHistoryState(false, null, false);
        }
    }

    /// <summary>
    /// Applies the screenshot-history default migration to
    /// <paramref name="settings"/> and returns the resolved
    /// <see cref="SnipSettings.HistoryEnabled"/>. Call after settings are
    /// loaded (and it is safe to call again before recording): once the
    /// marker is persisted, the persisted value is authoritative and is
    /// copied into <paramref name="settings"/> — which also repairs a
    /// stale in-memory <c>true</c> left over from the legacy default.
    /// When settings.json has no plugin entry yet (fresh install, host has
    /// not written it) the in-memory value is trusted as-is: the default is
    /// already off, and an explicit in-memory opt-in must not be undone by
    /// a file that simply does not exist yet.
    /// <paramref name="hasExistingEntries"/> is only invoked when the
    /// decision actually depends on it (legacy <c>true</c>, no marker).
    /// </summary>
    public static bool MigrateLegacyHistoryDefault(
        SnipSettings settings,
        Func<bool> hasExistingEntries,
        string? settingsFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hasExistingEntries);

        string path = settingsFilePath ?? PowerToysRunSettingsPath;
        var state = ReadPersistedHistoryState(path);
        if (!state.PluginEntryFound)
        {
            return settings.HistoryEnabled;
        }

        if (state.MigrationDone)
        {
            if (state.Enabled.HasValue)
            {
                settings.HistoryEnabled = state.Enabled.Value;
            }

            return settings.HistoryEnabled;
        }

        bool resolved = ResolveHistoryEnabled(
            state.Enabled,
            migrationDone: false,
            hasExistingEntries: state.Enabled == true && hasExistingEntries());
        settings.HistoryEnabled = resolved;

        // Persist the decision plus the marker so it is made exactly once
        // and a later explicit opt-in (which also writes the marker, see
        // BuildPatchesFromSettings) is never re-litigated. If this write
        // fails the next call re-derives the same decision.
        // Pass the original nullable path through: Persist treats null as
        // "the real settings file" and invalidates queued recordings when
        // the migration resolves to off.
        Persist(
            [
                OptionPatch.Bool(HistoryEnabledKey, resolved),
                OptionPatch.Number(HistoryOptInVersionKey, CurrentHistoryOptInVersion),
            ],
            settingsFilePath);
        return resolved;
    }

    /// <summary>
    /// A save that turns screenshot history off must also invalidate
    /// captures already queued for recording, or a pending recording would
    /// write its image after the user opted out. Only for the real
    /// settings file — temp-file saves in tests must not touch the user's
    /// history store. (Disabling via the PowerToys Settings page bypasses
    /// this persister; that path needs the same call where the host
    /// delivers the new value.)
    /// </summary>
    private static void InvalidateHistoryIfDisabling(
        IEnumerable<OptionPatch> patches,
        string? settingsFilePath)
    {
        if (settingsFilePath != null)
        {
            return;
        }

        foreach (var patch in patches)
        {
            if (patch.Key == HistoryEnabledKey
                && patch.Kind == OptionValueKind.Bool
                && patch.BoolValue == false)
            {
                // Only an actual on->off transition (or a not-yet-migrated
                // legacy value) can have recordings queued. Re-saving
                // settings while history is already off and migrated must
                // not churn the generation or create the history directory
                // for a user who never opted in.
                var state = ReadPersistedHistoryState(PowerToysRunSettingsPath);
                if (!state.PluginEntryFound
                    || (state.Enabled == false && state.MigrationDone))
                {
                    return;
                }

                ScreenshotHistoryStore.Default.InvalidatePendingAdds();
                return;
            }
        }
    }

    /// <summary>Builds patches covering every field of <paramref name="settings"/>.</summary>
    public static IReadOnlyList<OptionPatch> BuildPatchesFromSettings(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Persist the migrated value too, so a legacy 0/1/2 in settings.json
        // is overwritten with SimdPaddle (3) on the next save.
        MigrateLegacyOcrEngine(settings);
        var patches = new List<OptionPatch>
        {
            OptionPatch.Text("SaveDirectory", settings.SaveDirectory ?? string.Empty),
            OptionPatch.Bool("CopyAfterCapture", settings.CopyAfterCapture),
            OptionPatch.Bool("NotifyOnCopy", settings.NotifyOnCopy),
            OptionPatch.Bool("CheckForUpdates", settings.CheckForUpdates),
            OptionPatch.Bool("VerboseScrollLogging", settings.VerboseScrollLogging),
            OptionPatch.Bool("AutoSaveAfterCapture", settings.AutoSaveAfterCapture),
            OptionPatch.Text("FileNameTemplate", settings.FileNameTemplate ?? string.Empty),
            OptionPatch.Number("JpegQuality", Math.Clamp(settings.JpegQuality, 1, 100)),
            OptionPatch.ComboBox("DefaultSaveFormat", Enum.IsDefined(settings.DefaultSaveFormat) ? (int)settings.DefaultSaveFormat : (int)ImageFileFormat.Png),
            OptionPatch.Bool("OpenFolderAfterSave", settings.OpenFolderAfterSave),
            OptionPatch.Number("GifFrameIntervalMs", Math.Clamp(settings.GifFrameIntervalMs, 20, 1000)),
            OptionPatch.Number("GifMaxDimension", Math.Clamp(settings.GifMaxDimension, 240, 2560)),
            OptionPatch.Number("GifMaxFrames", Math.Clamp(settings.GifMaxFrames, 10, 600)),
            OptionPatch.Bool(HistoryEnabledKey, settings.HistoryEnabled),
            OptionPatch.Number("HistoryRetentionDays", Math.Clamp(settings.HistoryRetentionDays, 0, 3650)),

            // Settings-window save = explicit choice from now on: the
            // marker stops the legacy-default migration from re-deciding
            // HistoryEnabled on the next load (see MigrateLegacyHistoryDefault).
            OptionPatch.Number(HistoryOptInVersionKey, CurrentHistoryOptInVersion),
            OptionPatch.Number("CaptureDelayMs", Math.Clamp(settings.CaptureDelayMs, 0, 2000)),
            OptionPatch.Number("ScrollIntervalMs", Math.Clamp(settings.ScrollIntervalMs, 50, 1000)),
            OptionPatch.Number("ScrollMaxTiles", Math.Clamp(settings.ScrollMaxTiles, 10, 500)),
            OptionPatch.Text("GlobalHotkey", settings.GlobalHotkey ?? string.Empty),
            OptionPatch.Text("FullScreenHotkey", settings.FullScreenHotkey ?? string.Empty),
            OptionPatch.Text("WindowHotkey", settings.WindowHotkey ?? string.Empty),
            OptionPatch.Text("HistoryHotkey", settings.HistoryHotkey ?? string.Empty),
            OptionPatch.Text("ClipboardHotkey", settings.ClipboardHotkey ?? string.Empty),
            OptionPatch.Text("RepeatSelectionHotkey", settings.RepeatSelectionHotkey ?? string.Empty),

            // LastSelection is deliberately absent: the capture flow owns that
            // hidden option, and a settings-window draft must not overwrite a
            // selection captured after the window opened.
            OptionPatch.ComboBox("OcrEngine", (int)settings.OcrEngine),
            OptionPatch.ComboBox("OcrBackend", Enum.IsDefined(settings.OcrBackend) ? (int)settings.OcrBackend : (int)OcrBackendKind.Auto),
            OptionPatch.Bool("PrewarmOcrOnCapture", settings.PrewarmOcrOnCapture),
            OptionPatch.ComboBox("TranslatorProvider", Enum.IsDefined(settings.TranslatorProvider) ? (int)settings.TranslatorProvider : (int)TranslatorProvider.FirefoxNmt),
            OptionPatch.Text("TargetLanguage", settings.TargetLanguage ?? string.Empty),
            OptionPatch.Bool("TranslationCacheEnabled", settings.TranslationCacheEnabled),
            OptionPatch.Bool("PrewarmTranslatorOnTranslate", settings.PrewarmTranslatorOnTranslate),
            OptionPatch.Bool("LocalApiEnabled", settings.LocalApiEnabled),
            OptionPatch.Number("LocalApiPort", Math.Clamp(settings.LocalApiPort, 1024, 65535)),
            OptionPatch.Text("LocalApiAllowedOrigins", settings.LocalApiAllowedOrigins ?? string.Empty),
            OptionPatch.Text("UiLanguage", UiLanguageHelper.ToPersistedValue(settings.UiLanguage)),
            OptionPatch.Text("FirefoxNmtModelDir", settings.FirefoxNmtModelDir ?? string.Empty),
            OptionPatch.Text("FirefoxNmtSourceLanguage", string.IsNullOrWhiteSpace(settings.FirefoxNmtSourceLanguage) ? "auto" : settings.FirefoxNmtSourceLanguage),
            OptionPatch.Bool("FirefoxNmtOfflineMode", settings.FirefoxNmtOfflineMode),
            OptionPatch.Number("FirefoxNmtIdleUnloadMinutes", Math.Clamp(settings.FirefoxNmtIdleUnloadMinutes, 0, FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes)),

            // LastStrokeColorHex / LastStrokeWidth and RecentColors are
            // deliberately absent for the same reason as LastSelection:
            // the editor owns those hidden options (it schedules its own
            // patches on every pick), and a settings-window draft from
            // when the window opened must not roll back a stroke picked
            // since. They are not shown in the settings window either.
            OptionPatch.Bool("TextBackgroundEnabled", settings.TextBackgroundEnabled),
            OptionPatch.Text("TextBackgroundColorHex", string.IsNullOrWhiteSpace(settings.TextBackgroundColorHex) ? "#000000" : settings.TextBackgroundColorHex),
            OptionPatch.Number("TextBackgroundOpacityPercent", Math.Clamp(settings.TextBackgroundOpacityPercent, 0, 100)),
            OptionPatch.Bool("BeautifyEnabled", settings.BeautifyEnabled),
            OptionPatch.Number("BeautifyPadding", Math.Clamp(settings.BeautifyPadding, 0, 256)),
            OptionPatch.Number("BeautifyCornerRadius", Math.Clamp(settings.BeautifyCornerRadius, 0, 64)),
            OptionPatch.Bool("BeautifyShadow", settings.BeautifyShadow),
            OptionPatch.Number("BeautifyShadowIntensity", Math.Clamp(settings.BeautifyShadowIntensity, 0, 100)),
            OptionPatch.ComboBox("BeautifyBackgroundPreset", Enum.IsDefined(settings.BeautifyBackgroundPreset) ? (int)settings.BeautifyBackgroundPreset : (int)BeautifyBackgroundPreset.Solid),
            OptionPatch.Text("BeautifyBackgroundColorHex", settings.BeautifyBackgroundColorHex ?? string.Empty),
        };

        // The token patch is omitted — leaving the stored value untouched —
        // when the stored ciphertext could not be decrypted on this machine
        // (an empty in-memory token must not overwrite it) or when DPAPI
        // encryption itself fails (never fall back to plaintext, and never
        // abort the whole settings save over one secret).
        bool tokenUndecryptable = settings.LocalApiTokenUndecryptable
            && string.IsNullOrEmpty(settings.LocalApiToken);
        if (!tokenUndecryptable
            && SecretProtector.TryProtect(settings.LocalApiToken ?? string.Empty, out string storedToken))
        {
            patches.Add(OptionPatch.Text("LocalApiToken", storedToken));
        }

        return patches;
    }

    /// <summary>Used by tests with a temp file.</summary>
    internal static bool TryPatchPowerToysRunSettings(IEnumerable<OptionPatch> patches, string settingsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);
        ArgumentNullException.ThrowIfNull(patches);

        lock (WriteSync)
        {
            var merged = new Dictionary<string, OptionPatch>(StringComparer.Ordinal);
            Dictionary<string, OptionPatch>? queued;
            lock (QueueSync)
            {
                if (Pending.Remove(settingsFilePath, out queued) && queued != null)
                {
                    foreach (var patch in queued.Values)
                    {
                        merged[patch.Key] = patch;
                    }
                }
            }

            foreach (var patch in patches)
            {
                merged[patch.Key] = patch;
            }

            bool saved = WritePatches(merged.Values, settingsFilePath, allowRecovery: true);
            if (!saved && queued != null)
            {
                RestorePending(settingsFilePath, queued);
            }

            return saved;
        }
    }

    private static void RestorePending(string path, Dictionary<string, OptionPatch> values)
    {
        lock (QueueSync)
        {
            if (!Pending.TryGetValue(path, out var newer))
            {
                Pending[path] = values;
            }
            else
            {
                foreach (var patch in values)
                {
                    newer.TryAdd(patch.Key, patch.Value);
                }
            }

            // Re-arm the flush timer: without this, patches restored
            // after a failed write (host mid-save, transient lock) sat
            // pending until some unrelated future schedule, and were
            // lost on exit if none came. Only for the real settings
            // file — temp-file saves in tests must not leave a timer
            // writing after the test ends. Bounded retries keep a
            // permanently corrupt/unwritable file from looping forever;
            // an explicit save still recovers it and merges the queue.
            if (string.Equals(path, PowerToysRunSettingsPath, StringComparison.OrdinalIgnoreCase))
            {
                int retries = FlushRetries.TryGetValue(path, out int count) ? count + 1 : 1;
                FlushRetries[path] = retries;
                if (retries <= MaxFlushRetries)
                {
                    SaveTimer.Change(5000, Timeout.Infinite);
                }
            }
        }
    }

    // A settings.json larger than this is not a plausible PowerToys Run
    // settings file; treat it as corrupt instead of loading it whole.
    private const long MaxSettingsFileBytes = 16L * 1024 * 1024;

    /// <summary>Last-good copy kept next to settings.json for corrupt recovery.</summary>
    internal static string BackupPath(string settingsFilePath) => settingsFilePath + ".snip.bak";

    private static bool WritePatches(
        IEnumerable<OptionPatch> patches,
        string settingsFilePath,
        bool allowRecovery)
    {
        var list = patches as List<OptionPatch> ?? new List<OptionPatch>(patches);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // Recovery (quarantining a corrupt file) only on the last
            // attempt of an explicit save: a transient torn read while the
            // host itself is writing must not be mistaken for corruption,
            // and background queued patches never destroy the file — they
            // stay pending for the next flush instead.
            if (TryPatchOnce(list, settingsFilePath, allowRecovery && attempt == 2))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryPatchOnce(
        IReadOnlyList<OptionPatch> patches,
        string settingsFilePath,
        bool allowRecovery)
    {
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                Log.Info(
                    $"Snip settings persist: PowerToys Run settings not found at {settingsFilePath}; sidecar only if any.",
                    typeof(SnipSettingsPersister));
                return false;
            }

            string? original = ReadSettingsText(settingsFilePath);
            JsonObject? root = original == null ? null : TryParseRoot(original);
            if (root == null || FindPlugin(root) == null)
            {
                // Unparseable, oversized, or no plugin entry. A missing
                // plugin entry in an otherwise valid file is the host not
                // having written us yet — not corruption — unless the file
                // does not parse at all.
                if (root != null || !allowRecovery)
                {
                    if (root == null)
                    {
                        Log.Warn(
                            "Snip settings persist: settings.json is corrupt; leaving it untouched.",
                            typeof(SnipSettingsPersister));
                    }
                    else
                    {
                        Log.Info("Snip settings persist: plugin entry not in settings.json yet.", typeof(SnipSettingsPersister));
                    }

                    return false;
                }

                return RecoverCorruptSettings(patches, settingsFilePath, original);
            }

            return WritePatchedRoot(patches, settingsFilePath, root, original!);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings persist to settings.json failed: {ex.Message}", ex, typeof(SnipSettingsPersister));
            return false;
        }
    }

    /// <summary>
    /// Applies patches to <paramref name="root"/> and atomically replaces
    /// settings.json. TOCTOU-safe against the host saving concurrently:
    /// <see cref="File.Replace(string, string, string)"/> hands back the
    /// destination content as of the replace instant in the backup file;
    /// if that differs from what we based our edit on, the host wrote in
    /// the window and the patches are rebased onto the host's version
    /// instead of silently overwriting it. The backup doubles as the
    /// last-good copy for corrupt recovery.
    /// </summary>
    private static bool WritePatchedRoot(
        IReadOnlyList<OptionPatch> patches,
        string settingsFilePath,
        JsonObject root,
        string original)
    {
        string backup = BackupPath(settingsFilePath);
        bool replacedOnce = false;
        for (int rebase = 0; rebase < 5; rebase++)
        {
            var pluginObj = FindPlugin(root);
            if (pluginObj == null)
            {
                return false;
            }

            var options = FindArray(pluginObj, "additionalOptions", "AdditionalOptions");
            if (options == null)
            {
                options = new JsonArray();
                pluginObj["AdditionalOptions"] = options;
            }

            foreach (var patch in patches)
            {
                if (!string.IsNullOrWhiteSpace(patch.Key))
                {
                    UpsertOption(options, patch);
                }
            }

            string written = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            string tmp = settingsFilePath + ".snip." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                WriteTextFlushed(tmp, written);

                // Cheap pre-check: rebase before replacing when the host
                // already saved a newer version.
                string? current = ReadSettingsText(settingsFilePath);
                if (!string.Equals(original, current, StringComparison.Ordinal))
                {
                    if (current == null || TryParseRoot(current) is not { } currentRoot)
                    {
                        return false;
                    }

                    root = currentRoot;
                    original = current;
                    continue;
                }

                File.Replace(tmp, settingsFilePath, backup);
                replacedOnce = true;

                // The backup is the destination as of the replace instant.
                // Equal to our base: nobody raced us. Different: the host
                // saved between the pre-check and the replace — rebase
                // the patches onto the host version now in the backup.
                string? replaced = ReadSettingsText(backup);
                if (string.Equals(original, replaced, StringComparison.Ordinal))
                {
                    // Refresh the backup to the just-written document:
                    // File.Replace left the *previous* settings there,
                    // which after a secret migration still holds the
                    // legacy plaintext token the patch just removed from
                    // settings.json. The written document is also the
                    // better last-good copy for corrupt recovery.
                    TryRefreshBackup(backup, written);
                    Log.Info("Snip settings persisted to PowerToys Run settings.json", typeof(SnipSettingsPersister));
                    return true;
                }

                if (replaced == null || TryParseRoot(replaced) is not { } hostRoot)
                {
                    // The host's raced version is unreadable, but our
                    // patched file is already in place: reporting failure
                    // would leave the caller believing nothing was saved
                    // (and not publishing the applied snapshot) while the
                    // file on disk says otherwise.
                    Log.Warn(
                        "Snip settings persist: host version raced the replace and is unreadable; patched file kept.",
                        typeof(SnipSettingsPersister));
                    return true;
                }

                root = hostRoot;
                original = replaced;
            }
            finally
            {
                TryDelete(tmp);
            }
        }

        // Rebase budget exhausted. If at least one replace landed, the
        // patches are in the file (based on a recent host version) and
        // the save counts; only a save that never replaced anything —
        // the host kept writing through every pre-check — is a failure
        // the caller should retry/report.
        if (replacedOnce)
        {
            Log.Warn(
                "Snip settings persist: host kept racing the replace; last patched file kept.",
                typeof(SnipSettingsPersister));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Best-effort overwrite of the last-good backup with
    /// <paramref name="written"/> (see the clean-replace path in
    /// <see cref="WritePatchedRoot"/>). A failure only leaves the previous
    /// backup in place; the save itself already succeeded.
    /// </summary>
    private static void TryRefreshBackup(string backup, string written)
    {
        string tmp = backup + ".snip." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteTextFlushed(tmp, written);
            File.Move(tmp, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Snip settings backup refresh failed: {ex.Message}", typeof(SnipSettingsPersister));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    /// <summary>
    /// Corrupt settings.json recovery for an explicit save: the corrupt
    /// file is quarantined next to the original (never deleted), then the
    /// last-good backup — or, without one, a minimal default document
    /// containing only this plugin — is patched and put in place. The
    /// content must be stable across a re-read first, so a host write in
    /// flight is not quarantined.
    /// </summary>
    private static bool RecoverCorruptSettings(
        IReadOnlyList<OptionPatch> patches,
        string settingsFilePath,
        string? corruptText)
    {
        Thread.Sleep(50);
        string? reread = ReadSettingsText(settingsFilePath);
        if (!string.Equals(corruptText, reread, StringComparison.Ordinal))
        {
            return false;
        }

        string quarantine = settingsFilePath
            + ".corrupt-"
            + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N")[..8]
            + ".bak";

        JsonObject? root = null;
        string? backupText = ReadSettingsText(BackupPath(settingsFilePath));
        if (backupText != null)
        {
            root = TryParseRoot(backupText);
            if (root != null && FindPlugin(root) == null)
            {
                root = null;
            }
        }

        root ??= new JsonObject
        {
            ["plugins"] = new JsonArray
            {
                new JsonObject
                {
                    ["Id"] = PluginId,
                    ["AdditionalOptions"] = new JsonArray(),
                },
            },
        };

        var pluginObj = FindPlugin(root)!;
        var options = FindArray(pluginObj, "additionalOptions", "AdditionalOptions");
        if (options == null)
        {
            options = new JsonArray();
            pluginObj["AdditionalOptions"] = options;
        }

        foreach (var patch in patches)
        {
            if (!string.IsNullOrWhiteSpace(patch.Key))
            {
                UpsertOption(options, patch);
            }
        }

        string written = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        string tmp = settingsFilePath + ".snip." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteTextFlushed(tmp, written);

            // Move the corrupt file aside (preserved for manual recovery),
            // then move the recovered document in. If the host recreated
            // settings.json in between, the second move fails and the
            // outer retry re-reads the new file instead of clobbering it.
            File.Move(settingsFilePath, quarantine);
            try
            {
                File.Move(tmp, settingsFilePath);
            }
            catch
            {
                // Put the corrupt file back rather than leave no file.
                try
                {
                    File.Move(quarantine, settingsFilePath);
                }
                catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(
                        $"Snip settings recovery could not restore corrupt file; it remains at {quarantine}: {restoreEx.Message}",
                        typeof(SnipSettingsPersister));
                }

                throw;
            }

            Log.Warn(
                $"Snip settings.json was corrupt; quarantined to {quarantine} and recovered from {(backupText != null ? "last-good backup" : "defaults")}.",
                typeof(SnipSettingsPersister));
            return true;
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static JsonObject? FindPlugin(JsonObject root)
    {
        var plugins = FindArray(root, "plugins", "Plugins");
        if (plugins == null)
        {
            return null;
        }

        foreach (var node in plugins)
        {
            if (node is JsonObject po
                && string.Equals(GetString(po, "id", "Id"), PluginId, StringComparison.OrdinalIgnoreCase))
            {
                return po;
            }
        }

        return null;
    }

    private static JsonObject? TryParseRoot(string text)
    {
        try
        {
            // Tolerate hand-edited settings.json with comments / trailing
            // commas: those are readable files, not corruption, and must
            // not be quarantined (losing every other plugin's settings
            // to the backup/defaults recovery) over a comment. The
            // rewrite drops the comments but keeps all values.
            return JsonNode.Parse(
                text.Trim('\0'),
                nodeOptions: null,
                documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>File text, or null when missing/oversized (treated as corrupt).</summary>
    private static string? ReadSettingsText(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxSettingsFileBytes)
        {
            return null;
        }

        return File.ReadAllText(path);
    }

    private static void WriteTextFlushed(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static void UpsertOption(JsonArray options, OptionPatch patch)
    {
        JsonObject? target = null;
        for (int i = options.Count - 1; i >= 0; i--)
        {
            if (options[i] is JsonObject opt
                && string.Equals(GetString(opt, "key", "Key"), patch.Key, StringComparison.Ordinal))
            {
                if (target != null)
                {
                    // Duplicate key from a hand-edited settings.json: keep
                    // the first (the one readers take) and drop later stale
                    // copies so the file self-heals on write and first/last
                    // readers agree. Scanning backwards, every match after
                    // the first one found is an earlier duplicate to remove
                    // only once a still-earlier match exists; handled by
                    // reassigning target and removing the previous one.
                    options.Remove(target);
                }

                target = opt;
            }
        }

        if (target == null)
        {
            target = new JsonObject { ["Key"] = patch.Key };
            options.Add(target);
        }

        // Drop case-variant duplicates and stale fields of other kinds:
        // a hand-edited {"key":...,"value":false} patched as Bool must
        // not keep the lowercase "value" next to the new "Value" (our
        // own readers check lowercase first and would keep reading the
        // stale one), and a kind change must not leave the old kind's
        // field behind for a reader that picks by field presence.
        string keepField = patch.Kind switch
        {
            OptionValueKind.Text => "TextValue",
            OptionValueKind.Bool => "Value",
            OptionValueKind.Number => "NumberValue",
            _ => "ComboBoxValue",
        };
        foreach (string field in new[] { "key", "textValue", "value", "numberValue", "comboBoxValue" })
        {
            target.Remove(field);
        }

        foreach (string field in new[] { "TextValue", "Value", "NumberValue", "ComboBoxValue" })
        {
            if (field != keepField)
            {
                target.Remove(field);
            }
        }

        target["Key"] = patch.Key;

        switch (patch.Kind)
        {
            case OptionValueKind.Text:
                target["TextValue"] = patch.TextValue ?? string.Empty;
                break;
            case OptionValueKind.Bool:
                target["Value"] = patch.BoolValue ?? false;
                break;
            case OptionValueKind.Number:
                target["NumberValue"] = patch.NumberValue ?? 0;
                break;
            case OptionValueKind.ComboBox:
                target["ComboBoxValue"] = patch.ComboBoxValue ?? 0;
                break;
        }
    }

    private static JsonArray? FindArray(JsonObject obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (obj[n] is JsonArray arr)
            {
                return arr;
            }
        }

        return null;
    }

    private static string? GetString(JsonObject obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (obj[n] is JsonValue v && v.TryGetValue<string>(out var s))
            {
                return s;
            }
        }

        return null;
    }

    private static bool? GetBool(JsonObject obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (obj[n] is JsonValue v && v.TryGetValue<bool>(out var b))
            {
                return b;
            }
        }

        return null;
    }

    private static double? GetNumber(JsonObject obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (obj[n] is JsonValue v && v.TryGetValue<double>(out var d))
            {
                return d;
            }
        }

        return null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            SafeDirectoryDelete.DeleteRecursive(path);
            Log.Info($"Snip legacy OCR assets removed: {path}", typeof(SnipSettingsPersister));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Snip legacy OCR asset cleanup could not delete {path}: {ex.Message}", typeof(SnipSettingsPersister));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup; settings remain valid without the file.
        }
        catch (UnauthorizedAccessException)
        {
            // Same — never user-facing.
        }
    }
}
