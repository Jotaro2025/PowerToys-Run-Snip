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

    private static readonly object WriteSync = new();
    private static readonly object QueueSync = new();
    private static readonly Dictionary<string, Dictionary<string, OptionPatch>> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Timer SaveTimer = new(static _ => FlushPending(), null, Timeout.Infinite, Timeout.Infinite);
    private static int _legacyOcrCleanupStarted;

    /// <summary>Coalesces frequent UI patches; the latest value for each key wins.</summary>
    public static void SchedulePersist(IEnumerable<OptionPatch> patches, string? settingsFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        string path = settingsFilePath ?? PowerToysRunSettingsPath;
        lock (QueueSync)
        {
            if (!Pending.TryGetValue(path, out var values))
            {
                values = new Dictionary<string, OptionPatch>(StringComparer.Ordinal);
                Pending[path] = values;
            }

            foreach (var patch in patches)
            {
                values[patch.Key] = patch;
            }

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
                if (!WritePatches(batch.Value.Values, batch.Key))
                {
                    RestorePending(batch.Key, batch.Value);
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
        var list = patches as IList<OptionPatch> ?? new List<OptionPatch>(patches);
        if (list.Count == 0)
        {
            return false;
        }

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

    /// <summary>Builds patches covering every field of <paramref name="settings"/>.</summary>
    public static IReadOnlyList<OptionPatch> BuildPatchesFromSettings(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Persist the migrated value too, so a legacy 0/1/2 in settings.json
        // is overwritten with SimdPaddle (3) on the next save.
        MigrateLegacyOcrEngine(settings);
        return
        [
            OptionPatch.Text("SaveDirectory", settings.SaveDirectory ?? string.Empty),
            OptionPatch.Bool("CopyAfterCapture", settings.CopyAfterCapture),
            OptionPatch.Bool("AutoSaveAfterCapture", settings.AutoSaveAfterCapture),
            OptionPatch.Text("FileNameTemplate", settings.FileNameTemplate ?? string.Empty),
            OptionPatch.Number("JpegQuality", Math.Clamp(settings.JpegQuality, 1, 100)),
            OptionPatch.Bool("HistoryEnabled", settings.HistoryEnabled),
            OptionPatch.Number("CaptureDelayMs", settings.CaptureDelayMs),
            OptionPatch.Number("ScrollIntervalMs", settings.ScrollIntervalMs),
            OptionPatch.Number("ScrollMaxTiles", settings.ScrollMaxTiles),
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
            OptionPatch.ComboBox("OcrBackend", (int)settings.OcrBackend),
            OptionPatch.Bool("PrewarmOcrOnCapture", settings.PrewarmOcrOnCapture),
            OptionPatch.ComboBox("TranslatorProvider", (int)settings.TranslatorProvider),
            OptionPatch.Text("TargetLanguage", settings.TargetLanguage ?? string.Empty),
            OptionPatch.Bool("TranslationCacheEnabled", settings.TranslationCacheEnabled),
            OptionPatch.Bool("PrewarmTranslatorOnTranslate", settings.PrewarmTranslatorOnTranslate),
            OptionPatch.Bool("LocalApiEnabled", settings.LocalApiEnabled),
            OptionPatch.Number("LocalApiPort", settings.LocalApiPort),
            OptionPatch.Text("LocalApiToken", SecretProtector.Protect(settings.LocalApiToken ?? string.Empty)),
            OptionPatch.Text("LocalApiAllowedOrigins", settings.LocalApiAllowedOrigins ?? string.Empty),
            OptionPatch.Text("UiLanguage", UiLanguageHelper.ToPersistedValue(settings.UiLanguage)),
            OptionPatch.Text("FirefoxNmtModelDir", settings.FirefoxNmtModelDir ?? string.Empty),
            OptionPatch.Text("FirefoxNmtSourceLanguage", string.IsNullOrWhiteSpace(settings.FirefoxNmtSourceLanguage) ? "auto" : settings.FirefoxNmtSourceLanguage),
            OptionPatch.Bool("FirefoxNmtOfflineMode", settings.FirefoxNmtOfflineMode),
            OptionPatch.Number("FirefoxNmtIdleUnloadMinutes", settings.FirefoxNmtIdleUnloadMinutes),
            OptionPatch.Text("LastStrokeColorHex", string.IsNullOrWhiteSpace(settings.LastStrokeColorHex) ? "#EE204D" : settings.LastStrokeColorHex),
            OptionPatch.Number("LastStrokeWidth", settings.LastStrokeWidth > 0 ? settings.LastStrokeWidth : 3.0),

            // RecentColors is deliberately absent for the same reason as
            // LastSelection: the editor owns that hidden option.
            OptionPatch.Bool("TextBackgroundEnabled", settings.TextBackgroundEnabled),
            OptionPatch.Text("TextBackgroundColorHex", string.IsNullOrWhiteSpace(settings.TextBackgroundColorHex) ? "#000000" : settings.TextBackgroundColorHex),
            OptionPatch.Number("TextBackgroundOpacityPercent", Math.Clamp(settings.TextBackgroundOpacityPercent, 0, 100)),
            OptionPatch.Bool("BeautifyEnabled", settings.BeautifyEnabled),
            OptionPatch.Number("BeautifyPadding", Math.Clamp(settings.BeautifyPadding, 0, 256)),
            OptionPatch.Number("BeautifyCornerRadius", Math.Clamp(settings.BeautifyCornerRadius, 0, 64)),
            OptionPatch.Bool("BeautifyShadow", settings.BeautifyShadow),
            OptionPatch.Text("BeautifyBackgroundColorHex", settings.BeautifyBackgroundColorHex ?? string.Empty),
        ];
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

            bool saved = WritePatches(merged.Values, settingsFilePath);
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
                return;
            }

            foreach (var patch in values)
            {
                newer.TryAdd(patch.Key, patch.Value);
            }
        }
    }

    private static bool WritePatches(IEnumerable<OptionPatch> patches, string settingsFilePath)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (TryPatchOnce(patches, settingsFilePath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryPatchOnce(IEnumerable<OptionPatch> patches, string settingsFilePath)
    {
        string tmp = settingsFilePath + ".snip." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                Log.Info(
                    $"Snip settings persist: PowerToys Run settings not found at {settingsFilePath}; sidecar only if any.",
                    typeof(SnipSettingsPersister));
                return false;
            }

            var original = File.ReadAllText(settingsFilePath);
            var root = JsonNode.Parse(original.Trim('\0')) as JsonObject;
            if (root == null)
            {
                return false;
            }

            var plugins = FindArray(root, "plugins", "Plugins");
            if (plugins == null)
            {
                return false;
            }

            JsonObject? pluginObj = null;
            foreach (var node in plugins)
            {
                if (node is not JsonObject po)
                {
                    continue;
                }

                var id = GetString(po, "id", "Id");
                if (string.Equals(id, PluginId, StringComparison.OrdinalIgnoreCase))
                {
                    pluginObj = po;
                    break;
                }
            }

            if (pluginObj == null)
            {
                Log.Info("Snip settings persist: plugin entry not in settings.json yet.", typeof(SnipSettingsPersister));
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
                if (string.IsNullOrWhiteSpace(patch.Key))
                {
                    continue;
                }

                UpsertOption(options, patch);
            }

            var written = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, written);

            // Rebase the patches if the host saved while we were preparing this version.
            if (!string.Equals(original, File.ReadAllText(settingsFilePath), StringComparison.Ordinal))
            {
                return false;
            }

            File.Replace(tmp, settingsFilePath, destinationBackupFileName: null);
            Log.Info("Snip settings persisted to PowerToys Run settings.json", typeof(SnipSettingsPersister));
            return true;
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip settings persist to settings.json failed: {ex.Message}", ex, typeof(SnipSettingsPersister));
            return false;
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static void UpsertOption(JsonArray options, OptionPatch patch)
    {
        JsonObject? target = null;
        foreach (var node in options)
        {
            if (node is JsonObject opt
                && string.Equals(GetString(opt, "key", "Key"), patch.Key, StringComparison.Ordinal))
            {
                target = opt;
                break;
            }
        }

        if (target == null)
        {
            target = new JsonObject { ["Key"] = patch.Key };
            options.Add(target);
        }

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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            Directory.Delete(path, recursive: true);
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
