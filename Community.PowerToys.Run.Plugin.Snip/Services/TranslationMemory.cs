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
/// Cross-process: the Run plugin and a settings window (or a second
/// PowerToys instance) can hold this cache at once. Flush/Clear run under
/// a cross-process file lock, and every Lookup/Store/Flush first merges
/// on-disk changes made by another process: entries stored elsewhere
/// appear, a clear elsewhere drops this process's non-dirty entries
/// instead of being resurrected by the next flush, and a rotated salt
/// drops entries keyed under the old salt. Only entries stored in this
/// process since the last flush (dirty) overlay the disk state.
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

    // On-disk caps: MaxEntries small pairs serialize to a few MB; anything
    // far beyond that is foreign/tampered and must not be loaded whole.
    private const long MaxCacheFileBytes = 64L * 1024 * 1024;
    private const long MaxSaltFileBytes = 64 * 1024;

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

    // On-disk identity (existence + mtime + length) of the cache and salt
    // files as last seen by this process; a change means another process
    // wrote/cleared/rotated and the in-memory state must merge (see
    // MergeFromDiskLocked). Null = not yet observed.
    private static (bool Exists, long MtimeTicks, long Length)? _cacheStamp;
    private static (bool Exists, long MtimeTicks, long Length)? _saltStamp;

    // True on a thread currently holding the cross-process lock (Flush /
    // Clear), so salt generation under it does not try to re-acquire it.
    [ThreadStatic]
    private static bool _holdingCrossProcessLock;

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
                MergeFromDiskLocked();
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
            MergeFromDiskLocked();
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

                        entry.Dirty = true;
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
            MergeFromDiskLocked();
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < count; i++)
            {
                string source = sources[i];
                string translated = translations[i];
                if (string.IsNullOrWhiteSpace(source)
                    || string.IsNullOrWhiteSpace(translated)
                    || source.Length > 20000
                    || translated.Length > 20000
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
                    Dirty = true,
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

    /// <summary>
    /// Writes a snapshot without holding the lookup lock during encryption,
    /// serialization or disk I/O. Serialized across processes with a file
    /// lock, and merges other processes' on-disk changes first so their
    /// entries are not overwritten and their clear is not resurrected.
    /// </summary>
    public static void Flush()
    {
        lock (WriteSync)
        {
            using IDisposable? crossProcess = DownloadPathLock.AcquireBlocking(
                CacheFilePath, TimeSpan.FromSeconds(5));
            if (crossProcess == null)
            {
                // Another process is flushing/clearing; keep the revision
                // dirty so a later flush retries instead of racing it.
                Log.Warn("Snip translation cache flush deferred: cross-process lock busy.", typeof(TranslationMemory));
                ScheduleFlush();
                return;
            }

            _holdingCrossProcessLock = true;
            try
            {
                FlushLocked();
            }
            finally
            {
                _holdingCrossProcessLock = false;
            }
        }
    }

    private static void FlushLocked()
    {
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
                MergeFromDiskLocked();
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
                        _saltStamp = StampOf(SaltFilePath(path));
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
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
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
                        if (_entries.TryGetValue(item.Key, out var current)
                            && ReferenceEquals(current, item.Entry))
                        {
                            if (item.Ciphertext != null)
                            {
                                current.ProtectedValue ??= item.Ciphertext;
                            }

                            current.Dirty = false;
                        }
                    }

                    _writtenRevision = revision;
                    _diskHasPlaintext = false;
                    _cacheStamp = StampOf(path);
                    _saltStamp = StampOf(SaltFilePath(path));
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
            // Cross-process lock so a concurrent flush in another process
            // cannot rewrite the cache between the deletes below. On
            // timeout clear anyway: privacy beats serialization, and the
            // other process's merge-on-flush drops its non-dirty entries
            // when it sees the files gone.
            using IDisposable? crossProcess = DownloadPathLock.AcquireBlocking(
                CacheFilePath, TimeSpan.FromSeconds(5));
            if (crossProcess == null)
            {
                Log.Warn("Snip translation cache clear proceeding without cross-process lock (busy).", typeof(TranslationMemory));
            }

            _holdingCrossProcessLock = crossProcess != null;
            try
            {
                ClearLocked();
            }
            finally
            {
                _holdingCrossProcessLock = false;
            }
        }
    }

    private static void ClearLocked()
    {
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
                _cacheStamp = StampOf(CacheFilePath);
                _saltStamp = StampOf(SaltFilePath(CacheFilePath));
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
                _cacheStamp = null;
                _saltStamp = null;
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

    // Both variable fields are length-prefixed: target languages are
    // free text and may contain '|', so a bare separator would let
    // (target "a|b", source "c") collide with (target "a", source
    // "b|c") and serve a translation across targets. (Changing the
    // composite orphans previously stored keys; the cache is
    // disposable and entries expire on their own.)
    /// <summary>
    /// Composite lookup input. Keeps provider/target isolation; it is only
    /// ever fed into a keyed hash, never stored.
    /// </summary>
    private static string BuildCompositeKey(string providerKey, string targetLanguage, string source)
        => providerKey.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "|" + providerKey
            + "|" + targetLanguage.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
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

        // Generate under the cross-process lock when possible: two
        // processes generating different salts and overwriting each
        // other's salt file would orphan the loser's keys. Non-blocking
        // only — Sync is held here and Flush takes the locks in the
        // opposite order, so waiting could deadlock. If the lock is busy
        // (or already held by this thread, during Flush/Clear), generate
        // without the extra acquisition; when busy elsewhere the salt
        // stays ephemeral and unpersisted rather than clobbering the
        // other process's salt file, and merge-on-flush reconciles.
        IDisposable? lease = null;
        bool mayPersist = _holdingCrossProcessLock;
        if (!mayPersist && DownloadPathLock.TryAcquire(CacheFilePath, out lease))
        {
            mayPersist = true;
            if (TryLoadSaltLocked())
            {
                lease?.Dispose();
                return _salt!;
            }
        }

        try
        {
            _salt = RandomNumberGenerator.GetBytes(SaltLength);
            _saltPersisted = mayPersist && PersistSalt(CacheFilePath, _salt);
            if (_saltPersisted)
            {
                _saltStamp = StampOf(SaltFilePath(CacheFilePath));
            }

            return _salt;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static (bool Exists, long MtimeTicks, long Length) StampOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists
            ? (true, info.LastWriteTimeUtc.Ticks, info.Length)
            : (false, 0, 0);
    }

    private enum SaltFileState
    {
        Missing,
        Ok,
        Undecryptable,
    }

    /// <summary>Reads and decrypts the salt file without touching shared state.</summary>
    private static SaltFileState TryReadSaltFile(string saltPath, out byte[]? salt)
    {
        salt = null;
        try
        {
            if (!File.Exists(saltPath))
            {
                return SaltFileState.Missing;
            }

            if (new FileInfo(saltPath).Length > MaxSaltFileBytes)
            {
                throw new FormatException("Translation-memory salt file exceeds the size cap.");
            }

            string stored = File.ReadAllText(saltPath).Trim();
            if (!stored.StartsWith(SaltPrefix, StringComparison.Ordinal))
            {
                throw new FormatException("Unrecognized translation-memory salt format.");
            }

            byte[] cipher = Convert.FromBase64String(stored.Substring(SaltPrefix.Length));
            byte[] decrypted = ProtectedData.Unprotect(cipher, SaltEntropy, DataProtectionScope.CurrentUser);
            if (decrypted.Length < 16)
            {
                CryptographicOperations.ZeroMemory(decrypted);
                throw new FormatException("Translation-memory salt is too short.");
            }

            salt = decrypted;
            return SaltFileState.Ok;
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException
            || ex is IOException || ex is UnauthorizedAccessException
            || ex is PlatformNotSupportedException)
        {
            Log.Warn($"Snip translation cache salt could not be loaded ({ex.Message}); a new salt will be generated and salted entries dropped.", typeof(TranslationMemory));
            return SaltFileState.Undecryptable;
        }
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
        switch (TryReadSaltFile(saltPath, out byte[]? salt))
        {
            case SaltFileState.Ok:
                _salt = salt;
                _saltPersisted = true;
                _saltStamp = StampOf(saltPath);
                return true;
            case SaltFileState.Undecryptable:
                TryDelete(saltPath);
                _saltStamp = StampOf(saltPath);
                return false;
            default:
                _saltStamp = StampOf(saltPath);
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
            || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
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
                _cacheStamp = StampOf(path);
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
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException
            || ex is PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool IsExpired(Entry entry, long nowTicks)
        => nowTicks - entry.LastUsedUtcTicks > IdleTtl.Ticks
            || nowTicks - entry.CreatedUtcTicks > MaxAge.Ticks;

    /// <summary>
    /// Parses on-disk entries, migrating legacy key/value formats in
    /// memory. Caller holds Sync (salt state is guarded by it);
    /// <paramref name="hasSalt"/> is updated when a plaintext composite
    /// key forces salt generation.
    /// </summary>
    private static Dictionary<string, Entry> ParseDiskEntries(
        List<EntryDto> list,
        ref bool hasSalt,
        out bool migrated,
        out bool diskHasPlaintext)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        migrated = false;
        diskHasPlaintext = false;
        int undecryptable = 0;
        int orphanedSalted = 0;
        long now = DateTime.UtcNow.Ticks;

        // A foreign file with far more rows than the cap: keep only the
        // most recently used MaxEntries instead of decrypting all of it.
        if (list.Count > MaxEntries)
        {
            migrated = true;
            list = list
                .Where(dto => dto != null)
                .OrderByDescending(dto => dto.LastUsedUtcTicks)
                .Take(MaxEntries)
                .ToList();
        }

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
                diskHasPlaintext = true;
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
                diskHasPlaintext = true;
            }

            // Clamp future timestamps to now: a tampered entry dated
            // year 9999 would otherwise never expire and always win the
            // LRU trim.
            long lastUsed = Math.Min(dto.LastUsedUtcTicks, now);
            var entry = new Entry
            {
                Value = value,
                ProtectedValue = protectedValue,

                // Legacy files have no creation time; last use is the
                // best available proxy for the absolute-age cap.
                CreatedUtcTicks = dto.CreatedUtcTicks > 0
                    ? Math.Min(dto.CreatedUtcTicks, now)
                    : lastUsed,
                LastUsedUtcTicks = lastUsed,
            };
            if (IsExpired(entry, now))
            {
                migrated = true;
                continue;
            }

            entries[key] = entry;
        }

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

        return entries;
    }

    /// <summary>
    /// Merges on-disk changes made by another process since this process
    /// last observed the cache/salt files. Caller holds Sync and has run
    /// <see cref="EnsureLoaded"/>. No-op when the file stamps are
    /// unchanged (the common case: two stats per lookup batch).
    /// </summary>
    /// <remarks>
    /// Rules: a rotated/replaced salt invalidates every locally keyed
    /// entry (dirty included — their keys cannot be recomputed without
    /// the source text). A deleted cache/salt (clear elsewhere) drops
    /// non-dirty entries so they are not resurrected, keeping only this
    /// process's unflushed stores. Otherwise the disk entries are the
    /// base and dirty local entries overlay them.
    /// </remarks>
    private static void MergeFromDiskLocked()
    {
        string path = CacheFilePath;
        string saltPath = SaltFilePath(path);
        var cacheStamp = StampOf(path);
        var saltStamp = StampOf(saltPath);
        if (_cacheStamp == cacheStamp && _saltStamp == saltStamp)
        {
            return;
        }

        // Salt first: it decides whether local keys mean anything at all.
        if (_saltStamp != saltStamp)
        {
            switch (TryReadSaltFile(saltPath, out byte[]? diskSalt))
            {
                case SaltFileState.Ok when _salt == null:
                    _salt = diskSalt;
                    _saltPersisted = true;
                    break;
                case SaltFileState.Ok when !diskSalt!.AsSpan().SequenceEqual(_salt):
                    Log.Info("Snip translation cache salt was rotated by another process; dropping locally keyed entries.", typeof(TranslationMemory));
                    _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                    _salt = diskSalt;
                    _saltPersisted = true;
                    _revision++;
                    break;
                case SaltFileState.Ok:
                    _saltPersisted = true;
                    break;
                case SaltFileState.Undecryptable:
                    TryDelete(saltPath);
                    _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                    _salt = null;
                    _saltPersisted = false;
                    _revision++;
                    break;
                case SaltFileState.Missing when _saltPersisted:
                    // Salt file deleted elsewhere (clear): rotate locally
                    // too instead of re-persisting the old salt (which
                    // would make previously written keys verifiable
                    // again). Entries keyed under it, dirty included,
                    // cannot be re-keyed without the source text.
                    _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                    _salt = null;
                    _saltPersisted = false;
                    _revision++;
                    break;
            }
        }

        if (_cacheStamp != cacheStamp)
        {
            if (!cacheStamp.Exists)
            {
                // Cache deleted elsewhere (clear): do not resurrect.
                DropNonDirtyLocked();
                _diskHasPlaintext = false;
            }
            else
            {
                try
                {
                    var list = ReadCacheList(path);
                    if (list != null)
                    {
                        bool hasSalt = _salt != null;
                        var diskEntries = ParseDiskEntries(list, ref hasSalt, out bool migrated, out bool diskHasPlaintext);
                        foreach (var kv in _entries!)
                        {
                            if (kv.Value.Dirty)
                            {
                                diskEntries[kv.Key] = kv.Value;
                            }
                        }

                        _entries = diskEntries;
                        _diskHasPlaintext = diskHasPlaintext;
                        TrimLocked();
                        if (migrated)
                        {
                            _revision++;
                            ScheduleFlush();
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // Unreadable right now (another process mid-replace
                    // despite atomic moves, or corruption): keep local
                    // state; the stamp update below avoids re-reading
                    // until the file changes again. Flush will overwrite
                    // a corrupt file with the merged local state.
                    Log.Warn($"Snip translation cache merge read failed; keeping local entries: {ex.Message}", typeof(TranslationMemory));
                }
            }
        }

        _cacheStamp = StampOf(path);
        _saltStamp = StampOf(saltPath);

        // If nothing local is waiting to be written, the disk already
        // reflects the merged state; do not rewrite it on the next flush.
        if (_entries!.Values.All(entry => !entry.Dirty) && !_diskHasPlaintext)
        {
            _writtenRevision = _revision;
        }
    }

    private static void DropNonDirtyLocked()
    {
        var kept = _entries!
            .Where(kv => kv.Value.Dirty)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (kept.Count != _entries!.Count)
        {
            _entries = kept;
            _revision++;
        }
    }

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
                _cacheStamp = StampOf(path);
                _saltStamp = StampOf(SaltFilePath(path));
                return;
            }

            var list = ReadCacheList(path);
            if (list == null)
            {
                _cacheStamp = StampOf(path);
                _saltStamp = StampOf(SaltFilePath(path));
                return;
            }

            // Load (but do not yet generate) the salt: salted entries are
            // only reachable if the salt they were keyed with still exists.
            bool hasSalt = TryLoadSaltLocked();
            _entries = ParseDiskEntries(list, ref hasSalt, out bool migrated, out bool diskHasPlaintext);
            _diskHasPlaintext = diskHasPlaintext;
            TrimLocked();
            _cacheStamp = StampOf(path);
            _saltStamp = StampOf(SaltFilePath(path));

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
            _cacheStamp = StampOf(CacheFilePath);
            _saltStamp = StampOf(SaltFilePath(CacheFilePath));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn($"Snip translation cache load failed: {ex.Message}", typeof(TranslationMemory));
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            _cacheStamp = StampOf(CacheFilePath);
            _saltStamp = StampOf(SaltFilePath(CacheFilePath));
        }
    }

    /// <summary>
    /// Reads the cache JSON with a size cap; an oversized file is
    /// reported as unparseable (JsonException) so callers take their
    /// corrupt-cache path instead of loading it whole.
    /// </summary>
    private static List<EntryDto>? ReadCacheList(string path)
    {
        if (new FileInfo(path).Length > MaxCacheFileBytes)
        {
            throw new JsonException("Translation cache file exceeds the size cap.");
        }

        return JsonSerializer.Deserialize<List<EntryDto>>(File.ReadAllText(path));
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

        /// <summary>
        /// Stored (or re-keyed) in this process since the last flush.
        /// Only dirty entries overlay another process's on-disk state
        /// during a merge; non-dirty entries absent from disk were
        /// cleared/evicted elsewhere and are dropped, not resurrected.
        /// </summary>
        public bool Dirty { get; set; }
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
