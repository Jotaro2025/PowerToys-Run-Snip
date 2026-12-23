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
/// Keys are HMAC-SHA-256 of the composite lookup key under a per-install
/// random salt (the source text is not recoverable from the file, is not
/// retained in memory either, and low-entropy guesses such as menu labels
/// cannot be verified offline: the salt itself is DPAPI-encrypted in a
/// sibling <c>.salt</c> file), values are DPAPI-encrypted
/// (<see cref="DataProtectionScope.CurrentUser"/>, same mechanism as
/// <see cref="SecretProtector"/>), and entries expire after
/// <see cref="IdleTtl"/> without use or <see cref="MaxAge"/> since they were
/// stored, whichever comes first. Legacy files are migrated on load:
/// plaintext composite keys are re-keyed directly (the composite is known),
/// unsalted SHA-256 keys from the previous format stay lookup-able and are
/// re-keyed to the salted form on first hit, expired entries are dropped,
/// and the file is rewritten in the protected format via a scheduled flush.
/// If DPAPI encryption (or salt persistence) fails, the flush is aborted
/// rather than writing plaintext — and if the file on disk still holds
/// legacy plaintext, it is deleted instead of being left readable while
/// encryption keeps failing (the cache is disposable; entries stay in
/// memory and a later successful flush rewrites them protected).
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

    /// <summary>Current key format: HMAC-SHA-256 under the per-install salt.</summary>
    private const string KeyPrefix = "hmac256:";

    /// <summary>Previous key format: unsalted SHA-256; migrated on first hit.</summary>
    private const string LegacyKeyPrefix = "sha256:";

    private const string ValuePrefix = "dpapi:tm:v1:";
    private const string SaltPrefix = "dpapi:tm-salt:v1:";
    private const int SaltLength = 32;

    // Optional DPAPI entropy: scopes ciphertexts to this purpose (distinct
    // from the API-key entropy in SecretProtector).
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/TranslationMemory/v1");
    private static readonly byte[] SaltEntropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/TranslationMemory/salt/v1");

    private static readonly object Sync = new();
    private static readonly object WriteSync = new();
    private static readonly Timer FlushTimer = new(static _ => FlushFromTimer(), null, Timeout.Infinite, Timeout.Infinite);
    private static long _revision;
    private static long _writtenRevision;

    private static Dictionary<string, Entry>? _entries;
    private static string? _pathOverride;

    // Per-install HMAC salt. Loaded (or generated) lazily under Sync; the
    // persisted form is DPAPI-encrypted next to the cache file. When
    // persistence fails the salt is ephemeral for this process and Flush
    // retries persisting it before writing salted keys to disk.
    private static byte[]? _salt;
    private static bool _saltPersisted;

    // True while the cache file on disk still contains legacy plaintext
    // (composite keys or unencrypted values) that a successful flush has
    // not replaced yet. Drives the delete-on-encryption-failure cleanup.
    private static bool _diskHasPlaintext;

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

    /// <summary>Test hook: makes value encryption fail as DPAPI would.</summary>
    internal static bool ForceEncryptionFailureForTests { get; set; }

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

                string composite = BuildCompositeKey(providerKey, targetLanguage, source);
                string key = SaltedKey(composite);
                if (!_entries.TryGetValue(key, out var entry))
                {
                    // Previous format: unsalted SHA-256 key. The source is
                    // known here, so a hit can be re-keyed to the salted
                    // form immediately; the next flush persists only that.
                    string legacyKey = LegacyKey(composite);
                    if (_entries.TryGetValue(legacyKey, out entry))
                    {
                        _entries.Remove(legacyKey);
                        if (IsExpired(entry, now))
                        {
                            _revision++;
                            continue;
                        }

                        _entries[key] = entry;
                    }
                }

                if (entry != null)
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
                string composite = BuildCompositeKey(providerKey, targetLanguage, source);

                // Drop any previous-format entry for the same source so a
                // stale unsalted key cannot shadow the salted one.
                _entries.Remove(LegacyKey(composite));
                _entries[SaltedKey(composite)] = new Entry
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

    /// <summary>
    /// Timer entry point. An unhandled exception on a timer thread
    /// terminates the host process, and a best-effort cache write must never
    /// do that: <see cref="Flush"/> already handles the expected I/O and
    /// encryption failures, this guard catches anything else (serialization,
    /// unexpected runtime errors) and only logs it. Direct
    /// <see cref="Flush"/> callers keep the original behavior.
    /// </summary>
    private static void FlushFromTimer() => RunFlushGuarded(Flush);

    /// <summary>Runs a flush action, swallowing and logging any failure.</summary>
    internal static void RunFlushGuarded(Action flush)
    {
        try
        {
            flush();
        }
        catch (Exception ex)
        {
            try
            {
                Log.Warn($"Snip translation cache flush failed: {ex.Message}", typeof(TranslationMemory));
            }
            catch
            {
                // Logging must not become the failure that crashes the timer
                // thread; there is nowhere left to report to.
            }
        }
    }

    /// <summary>Writes a snapshot without holding the lookup lock during encryption, serialization or disk I/O.</summary>
    public static void Flush()
    {
        lock (WriteSync)
        {
            List<SnapshotEntry> snapshot;
            string path;
            long revision;
            byte[]? salt;
            bool saltPersisted;
            bool diskHasPlaintext;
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
                salt = _salt;
                saltPersisted = _saltPersisted;
                diskHasPlaintext = _diskHasPlaintext;
                snapshot = _entries.Select(kv => new SnapshotEntry(
                    kv.Key,
                    kv.Value,
                    kv.Value.Value,
                    kv.Value.ProtectedValue,
                    kv.Value.CreatedUtcTicks,
                    kv.Value.LastUsedUtcTicks)).ToList();
            }

            // Salted keys are only useful after a restart if the salt is on
            // disk. Persist it first (it may have been ephemeral, or the
            // salt file deleted externally); if that fails, abort like an
            // encryption failure instead of writing orphaned keys.
            if (salt != null
                && snapshot.Any(item => item.Key.StartsWith(KeyPrefix, StringComparison.Ordinal))
                && (!saltPersisted || !File.Exists(SaltFilePath(path)))
                && !PersistSalt(path, salt))
            {
                Log.Warn("Snip translation cache salt could not be persisted; not writing cache.", typeof(TranslationMemory));
                DeletePlaintextCacheIfNeeded(path, diskHasPlaintext);
                return;
            }

            if (salt != null)
            {
                lock (Sync)
                {
                    if (ReferenceEquals(_salt, salt))
                    {
                        _saltPersisted = true;
                    }
                }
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
                // Fail closed: never fall back to writing plaintext. If the
                // file already on disk still holds legacy plaintext, delete
                // it now — leaving it readable for as long as encryption
                // keeps failing would defeat the migration. Entries stay
                // in memory; a later successful flush rewrites them
                // protected. An already-protected file is left untouched.
                Log.Warn($"Snip translation cache encryption failed; not writing cache: {ex.Message}", typeof(TranslationMemory));
                DeletePlaintextCacheIfNeeded(path, diskHasPlaintext);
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
                    _diskHasPlaintext = false;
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
                _diskHasPlaintext = false;

                // Rotate the salt too: after a clear, previously written
                // keys (e.g. in a backup of the cache file) must not become
                // verifiable again under the same salt.
                _salt = null;
                _saltPersisted = false;
                TryDelete(CacheFilePath);
                TryDelete(SaltFilePath(CacheFilePath));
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
                _salt = null;
                _saltPersisted = false;
                _diskHasPlaintext = false;
                ForceEncryptionFailureForTests = false;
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
    /// Composite lookup input. Keeps provider/target isolation; it is only
    /// ever fed into a keyed hash, never stored.
    /// </summary>
    private static string BuildCompositeKey(string providerKey, string targetLanguage, string source)
        => providerKey.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "|" + providerKey
            + "|" + targetLanguage
            + "|" + source;

    /// <summary>
    /// Current lookup key: HMAC-SHA-256 under the per-install salt. Only the
    /// MAC reaches memory or disk, and without the DPAPI-protected salt a
    /// guessed source text cannot be verified against a stolen cache file.
    /// Caller must hold <see cref="Sync"/> (salt state is guarded by it).
    /// </summary>
    private static string SaltedKey(string compositeKey)
        => KeyPrefix + Convert.ToHexStringLower(
            HMACSHA256.HashData(EnsureSaltLocked(), Encoding.UTF8.GetBytes(compositeKey)));

    /// <summary>Previous unsalted key format, for migration lookups only.</summary>
    private static string LegacyKey(string compositeKey)
        => LegacyKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(compositeKey)));

    private static string SaltFilePath(string cacheFilePath) => cacheFilePath + ".salt";

    /// <summary>
    /// Returns the salt, loading the persisted one or generating (and
    /// best-effort persisting) a fresh random one. Caller holds Sync.
    /// </summary>
    private static byte[] EnsureSaltLocked()
    {
        if (_salt != null)
        {
            return _salt;
        }

        if (TryLoadSaltLocked())
        {
            return _salt!;
        }

        _salt = RandomNumberGenerator.GetBytes(SaltLength);
        _saltPersisted = PersistSalt(CacheFilePath, _salt);
        return _salt;
    }

    /// <summary>
    /// Loads the persisted salt if present and decryptable. A present but
    /// undecryptable salt file (other machine/user, corruption) is deleted
    /// so a fresh salt can replace it; salted entries from the old salt are
    /// dropped by <see cref="EnsureLoaded"/> in that case. Caller holds Sync.
    /// </summary>
    private static bool TryLoadSaltLocked()
    {
        if (_salt != null)
        {
            return true;
        }

        string saltPath = SaltFilePath(CacheFilePath);
        try
        {
            if (!File.Exists(saltPath))
            {
                return false;
            }

            string stored = File.ReadAllText(saltPath).Trim();
            if (!stored.StartsWith(SaltPrefix, StringComparison.Ordinal))
            {
                throw new FormatException("Unrecognized translation-memory salt format.");
            }

            byte[] cipher = Convert.FromBase64String(stored.Substring(SaltPrefix.Length));
            byte[] salt = ProtectedData.Unprotect(cipher, SaltEntropy, DataProtectionScope.CurrentUser);
            if (salt.Length < 16)
            {
                CryptographicOperations.ZeroMemory(salt);
                throw new FormatException("Translation-memory salt is too short.");
            }

            _salt = salt;
            _saltPersisted = true;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException
            || ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn($"Snip translation cache salt could not be loaded ({ex.Message}); a new salt will be generated and salted entries dropped.", typeof(TranslationMemory));
            TryDelete(saltPath);
            return false;
        }
    }

    /// <summary>
    /// Writes the DPAPI-encrypted salt next to the cache file (atomic via a
    /// temporary file). Returns false instead of throwing so flush/load can
    /// fail closed.
    /// </summary>
    private static bool PersistSalt(string cacheFilePath, byte[] salt)
    {
        string saltPath = SaltFilePath(cacheFilePath);
        string temporary = saltPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(saltPath);
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            Directory.CreateDirectory(directory);
            byte[] cipher = ProtectedData.Protect(salt, SaltEntropy, DataProtectionScope.CurrentUser);
            File.WriteAllText(temporary, SaltPrefix + Convert.ToBase64String(cipher));
            File.Move(temporary, saltPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException || ex is IOException
            || ex is UnauthorizedAccessException)
        {
            Log.Warn($"Snip translation cache salt could not be persisted: {ex.Message}", typeof(TranslationMemory));
            return false;
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    /// <summary>
    /// Deletes the on-disk cache when it still holds legacy plaintext and a
    /// protected rewrite just failed. No-op for an already-protected file.
    /// </summary>
    private static void DeletePlaintextCacheIfNeeded(string path, bool diskHasPlaintext)
    {
        if (!diskHasPlaintext)
        {
            return;
        }

        TryDelete(path);
        lock (Sync)
        {
            if (string.Equals(CacheFilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                _diskHasPlaintext = false;
            }
        }

        Log.Warn("Snip translation cache: deleted legacy plaintext cache file because the protected rewrite failed.", typeof(TranslationMemory));
    }

    private static string ProtectValue(string plain)
    {
        if (ForceEncryptionFailureForTests)
        {
            throw new CryptographicException("Forced encryption failure (test hook).");
        }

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
            int orphanedSalted = 0;

            // Load (but do not yet generate) the salt: salted entries are
            // only reachable if the salt they were keyed with still exists.
            bool hasSalt = TryLoadSaltLocked();
            foreach (var dto in list)
            {
                if (string.IsNullOrEmpty(dto?.Key) || string.IsNullOrEmpty(dto.Value))
                {
                    continue;
                }

                string key;
                if (dto.Key.StartsWith(KeyPrefix, StringComparison.Ordinal))
                {
                    if (!hasSalt)
                    {
                        // Salt lost/rotated/other user: these keys can never
                        // be looked up again, so drop rather than carry
                        // unreachable entries until expiry.
                        orphanedSalted++;
                        migrated = true;
                        continue;
                    }

                    key = dto.Key;
                }
                else if (dto.Key.StartsWith(LegacyKeyPrefix, StringComparison.Ordinal))
                {
                    // Unsalted SHA-256 from the previous format. The source
                    // text is not recoverable from the key, so the entry
                    // stays under its legacy key until a lookup hit
                    // re-keys it (see Lookup).
                    key = dto.Key;
                }
                else
                {
                    // Oldest format: plaintext composite key. The composite
                    // is known, so it can be salted right away — and the
                    // file on disk is plaintext until the rewrite lands.
                    _diskHasPlaintext = true;
                    migrated = true;
                    key = SaltedKey(dto.Key);
                    hasSalt = true;
                }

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
                    _diskHasPlaintext = true;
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

                _entries[key] = entry;
            }

            TrimLocked();
            if (undecryptable > 0)
            {
                Log.Warn(
                    $"Snip translation cache: dropped {undecryptable} entries that could not be decrypted (cache from another machine or user?).",
                    typeof(TranslationMemory));
            }

            if (orphanedSalted > 0)
            {
                Log.Warn(
                    $"Snip translation cache: dropped {orphanedSalted} salted entries whose salt is unavailable (salt file lost or cache from another machine or user?).",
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
        catch (JsonException ex)
        {
            // Unparseable cache: it may be a truncated legacy plaintext
            // file, and it can never be migrated or looked up. Delete it
            // instead of leaving possibly-readable text on disk forever.
            Log.Warn($"Snip translation cache load failed; deleting unparseable cache file: {ex.Message}", typeof(TranslationMemory));
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            _diskHasPlaintext = false;
            TryDelete(CacheFilePath);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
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
