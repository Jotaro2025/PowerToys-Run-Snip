// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Disk-backed translation memory for image translate. Screenshot text repeats
/// heavily (menu items, buttons, dialog titles), so exact source→translation
/// pairs are cached per provider/model/target language and reused instead of
/// running the model again.
/// </summary>
/// <remarks>
/// Privacy: screenshot text can be sensitive, so nothing readable is stored.
/// Keys are SHA-256 hashes of the composite lookup key (the source text is
/// not recoverable from the file, and is not retained in memory either),
/// values are DPAPI-encrypted (<see cref="DataProtectionScope.CurrentUser"/>,
/// same mechanism as <see cref="SecretProtector"/>), and entries expire after
/// <see cref="IdleTtl"/> without use or <see cref="MaxAge"/> since they were
/// stored, whichever comes first. Legacy plaintext files are migrated on
/// load: entries are re-keyed by hashing the legacy composite key (which is
/// exactly the pre-hash key format), expired entries are dropped, and the
/// file is rewritten in the protected format via a scheduled flush. If DPAPI
/// encryption fails, the flush is aborted rather than writing plaintext.
/// The cache is a single JSON file in LocalAppData, capped at
/// <see cref="MaxEntries"/> least-recently-used entries. Writes are explicit
/// (<see cref="Flush"/>) so a batch of stores costs one file write.
/// </remarks>
public static class TranslationMemory
{
    /// <summary>Maximum number of cached pairs; the least recently used are dropped.</summary>
    internal const int MaxEntries = 5000;

    /// <summary>Entries not used for this long expire.</summary>
    internal static readonly TimeSpan IdleTtl = TimeSpan.FromDays(30);

    /// <summary>Entries older than this expire even if still in use.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(90);

    private const string DirectoryName = "Community.PowerToys.Run.Plugin.Snip";
    private const string KeyPrefix = "sha256:";
    private const string ValuePrefix = "dpapi:tm:v1:";

    // Optional DPAPI entropy: scopes ciphertexts to this purpose (distinct
    // from the API-key entropy in SecretProtector).
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/TranslationMemory/v1");

    private static readonly object Sync = new();
    private static readonly object WriteSync = new();
    private static readonly Timer FlushTimer = new(static _ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    private static long _revision;
    private static long _writtenRevision;

    private static Dictionary<string, Entry>? _entries;
    private static string? _pathOverride;

    /// <summary>Number of cached pairs currently held in memory.</summary>
    public static int Count
    {
        get
        {
            lock (Sync)
            {
                EnsureLoaded();
                return _entries.Count;
            }
        }
    }

    /// <summary>Cache file location (overridable by tests).</summary>
    public static string CacheFilePath
        => _pathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerToys",
            "RunPlugins",
            DirectoryName,
            "translation-memory.json");

    /// <summary>
    /// Stable identity of the translation engine + model, so switching model or
    /// provider never serves a translation produced by a different one.
    /// </summary>
    public static string BuildProviderKey(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.TranslatorProvider switch
        {
            TranslatorProvider.FirefoxNmt => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"v2:firefoxnmt:{(string.IsNullOrWhiteSpace(settings.FirefoxNmtSourceLanguage) ? "auto" : settings.FirefoxNmtSourceLanguage.Trim().ToLowerInvariant())}"),
            _ => "off",
        };
    }

    /// <summary>
    /// Looks up <paramref name="sources"/>; the returned array has a null in
    /// every position that is not cached (or whose entry has expired).
    /// </summary>
    public static string[] Lookup(IReadOnlyList<string> sources, string providerKey, string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var result = new string[sources.Count];
        if (string.IsNullOrWhiteSpace(providerKey) || string.IsNullOrWhiteSpace(targetLanguage))
        {
            return result;
        }

        lock (Sync)
        {
            EnsureLoaded();
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < sources.Count; i++)
            {
                string source = sources[i];
                if (string.IsNullOrWhiteSpace(source))
                {
                    continue;
                }

                string key = BuildKey(providerKey, targetLanguage, source);
                if (_entries.TryGetValue(key, out var entry))
                {
                    if (IsExpired(entry, now))
                    {
                        _entries.Remove(key);
                        _revision++;
                        continue;
                    }

                    result[i] = entry.Value;
                    entry.LastUsedUtcTicks = now;
                    _revision++;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Stores translated pairs. Empty values, untranslated fallbacks (same text
    /// as the source) and whitespace-only sources are never cached.
    /// </summary>
    public static void Store(
        IReadOnlyList<string> sources,
        IReadOnlyList<string> translations,
        string providerKey,
        string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(translations);
        if (string.IsNullOrWhiteSpace(providerKey) || string.IsNullOrWhiteSpace(targetLanguage))
        {
            return;
        }

        int count = Math.Min(sources.Count, translations.Count);
        if (count == 0)
        {
            return;
        }

        lock (Sync)
        {
            EnsureLoaded();
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < count; i++)
            {
                string source = sources[i];
                string translated = translations[i];
                if (string.IsNullOrWhiteSpace(source)
                    || string.IsNullOrWhiteSpace(translated)
                    || string.Equals(source.Trim(), translated.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }

                _revision++;
                _entries[BuildKey(providerKey, targetLanguage, source)] = new Entry
                {
                    Value = translated.Trim(),
                    ProtectedValue = null,
                    CreatedUtcTicks = now,
                    LastUsedUtcTicks = now,
                };
            }

            TrimLocked();
        }
    }

    /// <summary>Coalesces writes from nearby captures and local API requests.</summary>
    public static void ScheduleFlush()
        => FlushTimer.Change(TimeSpan.FromMilliseconds(350), Timeout.InfiniteTimeSpan);

    /// <summary>Writes a snapshot without holding the lookup lock during encryption, serialization or disk I/O.</summary>
    public static void Flush()
    {
        lock (WriteSync)
        {
            List<SnapshotEntry> snapshot;
            string path;
            long revision;
            lock (Sync)
            {
                EnsureLoaded();
                if (_revision == _writtenRevision)
                {
                    return;
                }

                PruneExpiredLocked(DateTime.UtcNow.Ticks);
                TrimLocked();
                path = CacheFilePath;
                revision = _revision;
                snapshot = _entries.Select(kv => new SnapshotEntry(
                    kv.Key,
                    kv.Value,
                    kv.Value.Value,
                    kv.Value.ProtectedValue,
                    kv.Value.CreatedUtcTicks,
                    kv.Value.LastUsedUtcTicks)).ToList();
            }

            // Encrypt outside the lookup lock; ciphertexts are cached back
            // into the entries so later flushes only encrypt new values.
            var dtos = new List<EntryDto>(snapshot.Count);
            try
            {
                foreach (var item in snapshot)
                {
                    string protectedValue = item.ProtectedValue ?? ProtectValue(item.Value);
                    item.Ciphertext = protectedValue;
                    dtos.Add(new EntryDto
                    {
                        Key = item.Key,
                        Value = protectedValue,
                        CreatedUtcTicks = item.CreatedUtcTicks,
                        LastUsedUtcTicks = item.LastUsedUtcTicks,
                    });
                }
            }
            catch (CryptographicException ex)
            {
                // Fail closed: never fall back to writing plaintext.
                Log.Warn($"Snip translation cache encryption failed; not writing cache: {ex.Message}", typeof(TranslationMemory));
                return;
            }

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(directory))
                {
                    return;
                }

                Directory.CreateDirectory(directory);
                File.WriteAllText(temporary, JsonSerializer.Serialize(dtos, SerializerOptions));
                File.Move(temporary, path, overwrite: true);
                lock (Sync)
                {
                    foreach (var item in snapshot)
                    {
                        if (item.Ciphertext != null
                            && _entries.TryGetValue(item.Key, out var current)
                            && ReferenceEquals(current, item.Entry))
                        {
                            current.ProtectedValue ??= item.Ciphertext;
                        }
                    }

                    _writtenRevision = revision;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn($"Snip translation cache write failed: {ex.Message}", typeof(TranslationMemory));
            }
            finally
            {
                TryDelete(temporary);
            }
        }
    }

    /// <summary>
    /// Drops every cached translation (memory + disk), including queued
    /// snapshots. Wired to the settings page's one-click clear button.
    /// </summary>
    public static void Clear()
    {
        lock (WriteSync)
        {
            lock (Sync)
            {
                FlushTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                _writtenRevision = ++_revision;
                TryDelete(CacheFilePath);
            }
        }
    }

    /// <summary>Test hook: redirects the cache without letting old scheduled writes cross paths.</summary>
    internal static void SetPathForTests(string path)
    {
        lock (WriteSync)
        {
            lock (Sync)
            {
                FlushTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _pathOverride = path;
                _entries = null;
                _revision = 0;
                _writtenRevision = 0;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn($"Snip translation cache cleanup failed: {ex.Message}", typeof(TranslationMemory));
        }
    }

    private static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        WriteIndented = false,
    };

    /// <summary>
    /// Hashed lookup key. The composite input keeps provider/target isolation;
    /// only its SHA-256 reaches memory or disk, so source text cannot be
    /// recovered from either.
    /// </summary>
    private static string BuildKey(string providerKey, string targetLanguage, string source)
        => HashKey(
            providerKey.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "|" + providerKey
            + "|" + targetLanguage
            + "|" + source);

    private static string HashKey(string compositeKey)
        => KeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(compositeKey)));

    private static string ProtectValue(string plain)
    {
        byte[] data = Encoding.UTF8.GetBytes(plain);
        try
        {
            byte[] cipher = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
            return ValuePrefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static bool TryUnprotectValue(string stored, [NotNullWhen(true)] out string? plain)
    {
        plain = null;
        try
        {
            byte[] cipher = Convert.FromBase64String(stored.Substring(ValuePrefix.Length));
            byte[] data = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                plain = Encoding.UTF8.GetString(data);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException)
        {
            return false;
        }
    }

    private static bool IsExpired(Entry entry, long nowTicks)
        => nowTicks - entry.LastUsedUtcTicks > IdleTtl.Ticks
            || nowTicks - entry.CreatedUtcTicks > MaxAge.Ticks;

    [MemberNotNull(nameof(_entries))]
    private static void EnsureLoaded()
    {
        if (_entries != null)
        {
            return;
        }

        _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            string path = CacheFilePath;
            if (!File.Exists(path))
            {
                return;
            }

            var list = JsonSerializer.Deserialize<List<EntryDto>>(File.ReadAllText(path));
            if (list == null)
            {
                return;
            }

            long now = DateTime.UtcNow.Ticks;
            bool migrated = false;
            int undecryptable = 0;
            foreach (var dto in list)
            {
                if (string.IsNullOrEmpty(dto?.Key) || string.IsNullOrEmpty(dto.Value))
                {
                    continue;
                }

                // Legacy entries have a plaintext composite key and value;
                // hashing the legacy key yields exactly the current key.
                bool legacyKey = !dto.Key.StartsWith(KeyPrefix, StringComparison.Ordinal);
                string key = legacyKey ? HashKey(dto.Key) : dto.Key;

                string value;
                string? protectedValue;
                if (dto.Value.StartsWith(ValuePrefix, StringComparison.Ordinal))
                {
                    if (!TryUnprotectValue(dto.Value, out string? plain))
                    {
                        // Other machine/user or corrupted: drop the entry.
                        undecryptable++;
                        migrated = true;
                        continue;
                    }

                    value = plain;
                    protectedValue = dto.Value;
                }
                else
                {
                    value = dto.Value;
                    protectedValue = null;
                    migrated = true;
                }

                var entry = new Entry
                {
                    Value = value,
                    ProtectedValue = protectedValue,
                    // Legacy files have no creation time; last use is the
                    // best available proxy for the absolute-age cap.
                    CreatedUtcTicks = dto.CreatedUtcTicks > 0 ? dto.CreatedUtcTicks : dto.LastUsedUtcTicks,
                    LastUsedUtcTicks = dto.LastUsedUtcTicks,
                };
                if (IsExpired(entry, now))
                {
                    migrated = true;
                    continue;
                }

                migrated |= legacyKey;
                _entries[key] = entry;
            }

            TrimLocked();
            if (undecryptable > 0)
            {
                Log.Warn(
                    $"Snip translation cache: dropped {undecryptable} entries that could not be decrypted (cache from another machine or user?).",
                    typeof(TranslationMemory));
            }

            if (migrated)
            {
                // Rewrite promptly so plaintext / expired entries do not
                // linger on disk until the next store.
                _revision++;
                ScheduleFlush();
            }
        }
        catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
        {
            Log.Warn($"Snip translation cache load failed: {ex.Message}", typeof(TranslationMemory));
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
    }

    private static void PruneExpiredLocked(long nowTicks)
    {
        if (_entries == null || _entries.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var kv in _entries)
        {
            if (IsExpired(kv.Value, nowTicks))
            {
                (expired ??= new List<string>()).Add(kv.Key);
            }
        }

        if (expired != null)
        {
            foreach (string key in expired)
            {
                _entries.Remove(key);
            }

            _revision++;
        }
    }

    private static void TrimLocked()
    {
        if (_entries == null || _entries.Count <= MaxEntries)
        {
            return;
        }

        var keep = _entries
            .OrderByDescending(kv => kv.Value.LastUsedUtcTicks)
            .Take(MaxEntries)
            .ToList();
        _entries = keep.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    private sealed class Entry
    {
        public string Value { get; set; } = string.Empty;

        /// <summary>Cached DPAPI ciphertext for <see cref="Value"/>; null until first flush.</summary>
        public string? ProtectedValue { get; set; }

        public long CreatedUtcTicks { get; set; }

        public long LastUsedUtcTicks { get; set; }
    }

    private sealed class SnapshotEntry
    {
        public SnapshotEntry(string key, Entry entry, string value, string? protectedValue, long createdUtcTicks, long lastUsedUtcTicks)
        {
            Key = key;
            Entry = entry;
            Value = value;
            ProtectedValue = protectedValue;
            CreatedUtcTicks = createdUtcTicks;
            LastUsedUtcTicks = lastUsedUtcTicks;
        }

        public string Key { get; }

        public Entry Entry { get; }

        public string Value { get; }

        public string? ProtectedValue { get; }

        public long CreatedUtcTicks { get; }

        public long LastUsedUtcTicks { get; }

        public string? Ciphertext { get; set; }
    }

    private sealed class EntryDto
    {
        public string Key { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;

        public long CreatedUtcTicks { get; set; }

        public long LastUsedUtcTicks { get; set; }
    }
}
