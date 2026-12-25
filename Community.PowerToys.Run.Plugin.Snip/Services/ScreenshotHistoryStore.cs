// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Local screenshot history: the most recent captures made by this plugin,
/// kept so a capture can be reopened, re-edited, copied, saved or pinned
/// after the editor closed. Recording is opt-in
/// (<see cref="SnipSettings.HistoryEnabled"/> defaults to off) and only
/// fresh captures are recorded — clipboard images, opened files and
/// reopened history entries never enter (or re-enter) the history.
/// </summary>
/// <remarks>
/// Privacy: a screenshot may contain anything on screen, so original and
/// thumbnail PNGs are DPAPI-encrypted
/// (<see cref="DataProtectionScope.CurrentUser"/>) before they touch disk,
/// live only under LocalAppData (never roaming/cloud-synced by the plugin),
/// and are capped at <see cref="MaxEntries"/> entries and
/// <see cref="MaxTotalBytes"/> total, oldest evicted first. If DPAPI
/// encryption fails the entry is dropped rather than written in plaintext.
/// DPAPI CurrentUser is a boundary against other Windows users and offline
/// disk reads, NOT against code already running as the same user: any
/// same-user process can decrypt these files. The plaintext
/// <c>index.json</c> therefore carries no image fingerprint (older versions
/// stored a SHA-256 of the original PNG there, which would let anyone with
/// the index confirm a guessed image; the field is no longer written, and
/// the first locked load of a legacy index rewrites it without the
/// fingerprint instead of leaving it on disk until some later save —
/// de-duplication now compares decrypted bytes in memory only). Remaining
/// index metadata is limited to
/// timestamps, dimensions and sizes. The feature can be disabled and
/// cleared from settings; disabling stops new recording and invalidates
/// not-yet-recorded captures, but keeps existing entries until explicitly
/// cleared.
/// Storage layout: <c>index.json</c> (metadata plus a generation counter)
/// plus one <c>&lt;id&gt;.img</c> / <c>&lt;id&gt;.thumb</c> ciphertext file
/// per entry. The index is re-read under a lock on every operation (at most
/// 50 entries), so the recorder, history window and settings window always
/// agree. Mutations update the index before deleting files, so a failed
/// delete leaves at worst an orphan ciphertext file (swept on the next
/// <see cref="Add"/>, <see cref="List"/> or <see cref="Clear"/>), never an
/// index entry pointing at a deleted image. The byte cap is checked
/// against the actual ciphertext file lengths as well as the sizes recorded
/// in the index, so a legacy or tampered index cannot understate how much
/// disk the history occupies; <see cref="List"/> proactively prunes legacy
/// entries over the count/byte caps, and a single entry over the byte cap
/// is never recorded in the first place.
/// A named mutex serializes operations across processes (e.g. two
/// PowerToys Run instances); a generation counter persisted in the index
/// makes captures that were queued before a clear/disable discard
/// themselves instead of writing the image back afterwards.
/// Images the editor could not reopen (over
/// <see cref="ImageFileLoader.MaxImagePixels"/> /
/// <see cref="ImageFileLoader.MaxImageEdge"/>, the same caps the reopen
/// path enforces) and images without a thumbnail are not recorded at all,
/// rather than stored as unopenable entries.
/// </remarks>
public sealed class ScreenshotHistoryStore
{
    /// <summary>Maximum number of history entries kept.</summary>
    public const int MaxEntries = 50;

    /// <summary>
    /// Maximum total bytes kept. Enforced against the larger of the sizes
    /// recorded in the index and the actual ciphertext file lengths, so the
    /// on-disk footprint stays within the cap even for legacy entries whose
    /// index understates their size.
    /// </summary>
    public const long MaxTotalBytes = 200L * 1024 * 1024;

    private const string IndexFileName = "index.json";
    private const int IndexVersion = 1;

    // The index holds at most MaxEntries small metadata rows; anything
    // larger is corrupt/tampered and is quarantined instead of loaded.
    internal const long MaxIndexBytes = 4L * 1024 * 1024;

    // Subdirectory holding ciphertext that could not be rebuilt into an
    // entry after index corruption, preserved for manual recovery instead
    // of being swept as orphans. Clear() removes it with everything else.
    internal const string QuarantineDirectoryName = "quarantine";

    // Bounded wait for the cross-process mutex: a wedged or slow peer must
    // not hang the caller (Delete/Clear can run on a UI thread). On timeout
    // the operation fails soft (Add/Delete/Clear report failure, List is
    // empty) and the user can retry.
    private static readonly TimeSpan DefaultCrossProcessLockTimeout = TimeSpan.FromSeconds(5);

    // Optional DPAPI entropy: scopes ciphertexts to this purpose (distinct
    // from the API-key and translation-memory entropies).
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/ScreenshotHistory/v1");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _mutexName;
    private readonly TimeSpan _crossProcessLockTimeout;
    private readonly long _maxTotalBytes;

    // Highest generation this process has invalidated (clear/disable) or
    // observed. The persisted index generation is the cross-process source
    // of truth; this floor additionally covers the case where persisting a
    // bump failed (mutex timeout / IO error) so queued adds in this process
    // still discard themselves.
    private long _generationFloor;

    public ScreenshotHistoryStore(string directory)
        : this(directory, DefaultCrossProcessLockTimeout)
    {
    }

    internal ScreenshotHistoryStore(
        string directory,
        TimeSpan crossProcessLockTimeout,
        long maxTotalBytes = MaxTotalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes);
        _directory = directory;
        _crossProcessLockTimeout = crossProcessLockTimeout;
        _maxTotalBytes = maxTotalBytes;
        _mutexName = BuildMutexName(directory);
    }

    /// <summary>
    /// Default store under LocalAppData, next to the translation memory:
    /// <c>%LocalAppData%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\history</c>.
    /// </summary>
    public static ScreenshotHistoryStore Default { get; } = new ScreenshotHistoryStore(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerToys",
            "RunPlugins",
            "Community.PowerToys.Run.Plugin.Snip",
            "history"));

    /// <summary>Directory holding the index and encrypted image files.</summary>
    public string DirectoryPath => _directory;

    /// <summary>Named-mutex name serializing this directory across processes (tests).</summary>
    internal string MutexName => _mutexName;

    /// <summary>
    /// Only images newly captured by this plugin are recorded. Clipboard
    /// images, opened files and reopened history entries are the user's
    /// existing data, not new captures, and must not be silently persisted
    /// (again) just because they were edited/confirmed here.
    /// </summary>
    internal static bool IsRecordableOrigin(ImageEditOrigin origin)
        => origin == ImageEditOrigin.Capture;

    /// <summary>
    /// True when an image of these dimensions could be reopened from
    /// history. Uses the exact caps the reopen path
    /// (<see cref="ImageFileLoader.DecodeBytes"/>) enforces, so recording
    /// and reopening can never disagree: an over-limit capture (e.g. a
    /// &gt;100 MP scrolling stitch, whose thumbnail decode also fails) is
    /// not recorded instead of becoming an unopenable history entry.
    /// </summary>
    internal static bool IsWithinPixelLimits(int pixelWidth, int pixelHeight)
        => ImageFileLoader.ValidateDimensions(pixelWidth, pixelHeight) == ImageLoadError.None;

    /// <summary>
    /// Current history generation, read fresh from the index (the file is
    /// replaced atomically, so this lock-free read sees a complete old or
    /// new index). Callers queueing a recording snapshot this synchronously
    /// at confirm time and pass it to <see cref="Add"/> as
    /// <c>expectedGeneration</c>; a clear/disable after the snapshot bumps
    /// the generation and the queued recording discards itself. This
    /// lock-free read never rewrites the index (legacy-fingerprint erasure
    /// happens on the next locked operation).
    /// </summary>
    public long SnapshotGeneration()
    {
        long fromIndex = 0;
        try
        {
            string path = Path.Combine(_directory, IndexFileName);
            if (File.Exists(path) && new FileInfo(path).Length <= MaxIndexBytes)
            {
                var index = JsonSerializer.Deserialize<HistoryIndex>(File.ReadAllText(path), JsonOptions);
                fromIndex = index?.Generation ?? 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"Snip history generation snapshot failed: {ex.Message}", typeof(ScreenshotHistoryStore));
        }

        return Math.Max(fromIndex, Interlocked.Read(ref _generationFloor));
    }

    /// <summary>
    /// Invalidates recordings queued before now (history was just disabled):
    /// bumps the persisted generation so any <see cref="Add"/> carrying an
    /// older <c>expectedGeneration</c> — in this or another process —
    /// discards itself instead of writing after the disable. Existing
    /// entries are kept. Returns <c>false</c> when the bump could not be
    /// persisted (cross-process mutex timeout / IO error): an in-memory
    /// floor still invalidates this process's queued adds, but another
    /// process's queued recording may still write, so callers must not
    /// report the invalidation as done.
    /// </summary>
    public bool InvalidatePendingAdds()
    {
        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                RaiseGenerationFloor(LoadIndex().Generation + 1);
                return false;
            }

            try
            {
                var state = LoadIndex(persistCleanedIndex: true);
                if (state.ReadFailed)
                {
                    RaiseGenerationFloor(state.Generation + 1);
                    return false;
                }

                long next = state.Generation + 1;
                SaveIndex(state.Entries, next);
                RaiseGenerationFloor(next);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RaiseGenerationFloor(LoadIndex().Generation + 1);
                Log.Warn($"Snip history generation bump failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return false;
            }
        }
    }

    /// <summary>
    /// Records a fresh capture. Returns null (recording skipped) when the
    /// origin is not <see cref="ImageEditOrigin.Capture"/>, the image is
    /// over the reopen pixel caps, the thumbnail is empty, the generation
    /// moved on since <paramref name="expectedGeneration"/> was snapshot
    /// (cleared/disabled meanwhile), the entry alone exceeds
    /// <see cref="MaxTotalBytes"/> (the same cap the total is held to, so a
    /// single huge capture cannot occupy the whole history), the
    /// cross-process lock timed out, or recording failed — the caller
    /// treats history as best-effort and never blocks the capture flow on it. An identical image already in
    /// history (compared on decrypted bytes in memory; no fingerprint is
    /// stored) is moved to the front instead of duplicated.
    /// </summary>
    public ScreenshotHistoryEntry? Add(
        byte[] pngBytes,
        byte[] thumbnailPngBytes,
        int pixelWidth,
        int pixelHeight,
        ImageEditOrigin origin,
        DateTimeOffset? createdUtc = null,
        long? expectedGeneration = null,
        int retentionDays = 0)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        ArgumentNullException.ThrowIfNull(thumbnailPngBytes);
        if (pngBytes.Length == 0
            || thumbnailPngBytes.Length == 0
            || (long)pngBytes.Length + thumbnailPngBytes.Length > _maxTotalBytes
            || !IsRecordableOrigin(origin)
            || !IsWithinPixelLimits(pixelWidth, pixelHeight))
        {
            return null;
        }

        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                return null;
            }

            string? newId = null;
            try
            {
                Directory.CreateDirectory(_directory);
                var state = LoadIndex(persistCleanedIndex: true);
                if (state.ReadFailed)
                {
                    return null;
                }

                var entries = state.Entries;
                if (expectedGeneration.HasValue
                    && (expectedGeneration.Value != state.Generation
                        || expectedGeneration.Value < Interlocked.Read(ref _generationFloor)))
                {
                    // Cleared or disabled after this capture was queued:
                    // writing it now would resurrect history the user just
                    // removed / opted out of.
                    Log.Info(
                        "Snip history recording discarded: history was cleared or disabled while it was queued.",
                        typeof(ScreenshotHistoryStore));
                    return null;
                }

                var now = createdUtc ?? DateTimeOffset.UtcNow;

                var existing = entries.FirstOrDefault(e =>
                    e.ByteSize == pngBytes.Length
                    && ReadEncryptedCore(e.Id, thumbnail: false) is { } stored
                    && stored.AsSpan().SequenceEqual(pngBytes));
                if (existing != null)
                {
                    var touched = existing with { CreatedUtc = now, Origin = origin };
                    entries.Remove(existing);
                    entries.Add(touched);
                    PruneAndSave(entries, protectedId: touched.Id, state.Generation, retentionDays, now);
                    SweepOrphans(entries);
                    return touched;
                }

                string id = Guid.NewGuid().ToString("N");
                newId = id;
                if (!TryWriteEncrypted(ImagePath(id), pngBytes)
                    || !TryWriteEncrypted(ThumbnailPath(id), thumbnailPngBytes))
                {
                    TryDelete(ImagePath(id));
                    TryDelete(ThumbnailPath(id));
                    return null;
                }

                // The cap is on what history occupies on disk: DPAPI
                // ciphertext is slightly larger than the plaintext checked
                // above, so verify the actual file lengths before the
                // entry enters the index. A single entry over the cap is
                // not recorded (List would prune it as legacy over-cap).
                if (SaturatingAdd(ActualFileLength(ImagePath(id)), ActualFileLength(ThumbnailPath(id)))
                    > _maxTotalBytes)
                {
                    TryDelete(ImagePath(id));
                    TryDelete(ThumbnailPath(id));
                    Log.Info(
                        "Snip history recording skipped: single entry exceeds the history size cap.",
                        typeof(ScreenshotHistoryStore));
                    return null;
                }

                var entry = new ScreenshotHistoryEntry
                {
                    Id = id,
                    CreatedUtc = now,
                    PixelWidth = pixelWidth,
                    PixelHeight = pixelHeight,
                    ByteSize = pngBytes.Length,
                    ThumbnailByteSize = thumbnailPngBytes.Length,
                    Origin = origin,
                };
                entries.Add(entry);
                PruneAndSave(entries, protectedId: id, state.Generation, retentionDays, now);
                SweepOrphans(entries);
                return entry;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The index update is atomic and happens before any file
                // deletion, so on failure the index still describes the old
                // state; remove only files this call newly created.
                if (newId != null)
                {
                    TryDelete(ImagePath(newId));
                    TryDelete(ThumbnailPath(newId));
                }

                Log.Warn($"Snip history record failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return null;
            }
        }
    }

    /// <summary>
    /// All entries, newest first. Listing is also the maintenance pass for
    /// state no <see cref="Add"/> may ever follow: entries whose image file
    /// vanished, single entries over the byte cap, and legacy entries over
    /// the count/byte caps (measured by actual file lengths, not just the
    /// sizes the index claims) are pruned from the index, their files
    /// deleted, and orphan ciphertext swept — all under the store locks.
    /// If persisting the pruned index fails, the pruned list is still
    /// returned but no file is deleted, so the on-disk index never points
    /// at a deleted image.
    /// </summary>
    public IReadOnlyList<ScreenshotHistoryEntry> List(int retentionDays = 0, DateTimeOffset? nowUtc = null)
    {
        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                return [];
            }

            var state = LoadIndex(persistCleanedIndex: true);
            if (state.ReadFailed)
            {
                // Transient lock: report empty but touch nothing — the
                // maintenance below would prune/sweep every real entry.
                return [];
            }

            var entries = state.Entries
                .Where(e => File.Exists(ImagePath(e.Id)))
                .ToList();
            bool changed = entries.Count != state.Entries.Count;

            var evictIds = entries
                .Where(e => !e.IsPinned && EffectiveByteSize(e) > _maxTotalBytes)
                .Select(e => e.Id)
                .ToList();
            evictIds.AddRange(SelectExpiredEvictions(
                entries.Where(e => !evictIds.Contains(e.Id)).ToList(),
                retentionDays,
                nowUtc ?? DateTimeOffset.UtcNow));
            var remaining = entries.Where(e => !evictIds.Contains(e.Id)).ToList();
            evictIds.AddRange(SelectEvictions(
                remaining.OrderBy(e => e.CreatedUtc).ToList(),
                MaxEntries,
                _maxTotalBytes,
                protectedId: null,
                EffectiveByteSize));
            if (evictIds.Count > 0)
            {
                entries.RemoveAll(e => evictIds.Contains(e.Id));
                changed = true;
            }

            if (changed)
            {
                try
                {
                    SaveIndex(entries, state.Generation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(
                        $"Snip history prune could not be persisted: {ex.Message}",
                        typeof(ScreenshotHistoryStore));
                    return entries.OrderByDescending(e => e.IsPinned).ThenByDescending(e => e.CreatedUtc).ToList();
                }

                foreach (string evictId in evictIds)
                {
                    TryDelete(ImagePath(evictId));
                    TryDelete(ThumbnailPath(evictId));
                }
            }

            SweepOrphans(entries);
            return entries.OrderByDescending(e => e.IsPinned).ThenByDescending(e => e.CreatedUtc).ToList();
        }
    }

    /// <summary>Stars/pins or unpins one entry. Returns true when it existed.</summary>
    public bool SetPinned(string id, bool isPinned)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                return false;
            }

            try
            {
                var state = LoadIndex(persistCleanedIndex: true);
                if (state.ReadFailed)
                {
                    return false;
                }

                int index = state.Entries.FindIndex(e => e.Id == id);
                if (index < 0)
                {
                    return false;
                }

                var current = state.Entries[index];
                if (current.IsPinned == isPinned)
                {
                    return true;
                }

                state.Entries[index] = current with { IsPinned = isPinned };
                SaveIndex(state.Entries, state.Generation);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Snip history pin toggle failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return false;
            }
        }
    }

    /// <summary>
    /// Returns ids of unpinned entries older than <paramref name="retentionDays"/>
    /// relative to <paramref name="nowUtc"/>. Zero or negative disables expiry.
    /// </summary>
    internal static IReadOnlyList<string> SelectExpiredEvictions(
        IReadOnlyList<ScreenshotHistoryEntry> entries,
        int retentionDays,
        DateTimeOffset nowUtc,
        string? protectedId = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (retentionDays <= 0)
        {
            return [];
        }

        DateTimeOffset cutoff = nowUtc.AddDays(-retentionDays);
        return entries
            .Where(e => !e.IsPinned && e.Id != protectedId && e.CreatedUtc < cutoff)
            .Select(e => e.Id)
            .ToList();
    }

    /// <summary>Number of entries currently stored.</summary>
    public int Count => List().Count;

    /// <summary>Decrypted original PNG bytes, or null when missing/undecryptable.</summary>
    public byte[]? GetImagePng(string id) => ReadEncrypted(id, thumbnail: false);

    /// <summary>Decrypted thumbnail PNG bytes, or null when missing/undecryptable.</summary>
    public byte[]? GetThumbnailPng(string id) => ReadEncrypted(id, thumbnail: true);

    /// <summary>
    /// Deletes one entry and its files. Returns true when it existed. The
    /// index is updated before the files are deleted: if the index write
    /// fails nothing is removed and false is returned; if a file delete
    /// fails the entry is still gone from the index and the orphan
    /// ciphertext is swept on the next <see cref="Add"/>/<see cref="List"/>.
    /// </summary>
    public bool Delete(string id)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                return false;
            }

            try
            {
                var state = LoadIndex(persistCleanedIndex: true);
                var entry = state.Entries.FirstOrDefault(e => e.Id == id);
                if (entry == null)
                {
                    return false;
                }

                state.Entries.Remove(entry);
                SaveIndex(state.Entries, state.Generation);
                TryDelete(ImagePath(id));
                TryDelete(ThumbnailPath(id));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Snip history delete failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return false;
            }
        }
    }

    /// <summary>
    /// Deletes every entry and file (including orphan ciphertext no index
    /// entry references) and bumps the generation so recordings queued
    /// before the clear discard themselves. Returns <c>true</c> only when
    /// the empty index was persisted; on cross-process mutex timeout or an
    /// index write failure nothing was deleted and <c>false</c> is
    /// returned, so the caller can tell the user the history was NOT
    /// cleared instead of reporting success. An empty <c>index.json</c>
    /// carrying the new generation remains — that counter is what stops a
    /// queued recording in another process from writing the cleared
    /// history back.
    /// </summary>
    public bool Clear()
    {
        lock (_sync)
        {
            using var crossProcess = AcquireCrossProcessLock();
            if (crossProcess == null)
            {
                RaiseGenerationFloor(LoadIndex().Generation + 1);
                return false;
            }

            long next;
            try
            {
                var state = LoadIndex(persistCleanedIndex: true);
                next = state.Generation + 1;
                SaveIndex([], next);
                RaiseGenerationFloor(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RaiseGenerationFloor(LoadIndex().Generation + 1);
                Log.Warn($"Snip history clear failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return false;
            }

            // Index is already empty: file deletion is best-effort cleanup
            // of now-unreferenced ciphertext (leftovers are swept later).
            try
            {
                if (Directory.Exists(_directory))
                {
                    foreach (string file in Directory.EnumerateFiles(_directory))
                    {
                        if (IsHistoryDataFile(file)
                            || Path.GetFileName(file).StartsWith("index.corrupt-", StringComparison.Ordinal))
                        {
                            TryDelete(file);
                        }
                    }

                    string quarantine = Path.Combine(_directory, QuarantineDirectoryName);
                    if (Directory.Exists(quarantine))
                    {
                        SafeDirectoryDelete.DeleteRecursive(quarantine);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Snip history clear file cleanup failed: {ex.Message}", typeof(ScreenshotHistoryStore));
            }

            return true;
        }
    }

    /// <summary>
    /// Pure eviction policy: given entries oldest-to-newest, returns the ids to
    /// evict (oldest first) so at most <paramref name="maxEntries"/> entries
    /// and <paramref name="maxTotalBytes"/> bytes remain. The last
    /// remaining entry (and <paramref name="protectedId"/>) is never
    /// evicted by this policy; single entries over the byte cap are
    /// rejected/pruned separately by <see cref="Add"/>/<see cref="List"/>,
    /// so what remains here is always within the cap on its own.
    /// </summary>
    internal static IReadOnlyList<string> SelectEvictions(
        IReadOnlyList<ScreenshotHistoryEntry> entriesOldestFirst,
        int maxEntries,
        long maxTotalBytes,
        string? protectedId = null)
        => SelectEvictions(entriesOldestFirst, maxEntries, maxTotalBytes, protectedId, static e => e.TotalByteSize);

    /// <summary>
    /// <see cref="SelectEvictions(IReadOnlyList{ScreenshotHistoryEntry}, int, long, string)"/>
    /// with a caller-supplied effective size per entry (the store passes
    /// the larger of the indexed sizes and the actual file lengths, so a
    /// legacy index understating sizes cannot keep history over the cap).
    /// Sizes are summed saturatingly: a tampered index claiming near-
    /// <see cref="long.MaxValue"/> bytes must read as over-cap, not wrap
    /// negative and read as empty.
    /// </summary>
    internal static IReadOnlyList<string> SelectEvictions(
        IReadOnlyList<ScreenshotHistoryEntry> entriesOldestFirst,
        int maxEntries,
        long maxTotalBytes,
        string? protectedId,
        Func<ScreenshotHistoryEntry, long> effectiveByteSize)
    {
        ArgumentNullException.ThrowIfNull(entriesOldestFirst);
        ArgumentNullException.ThrowIfNull(effectiveByteSize);
        var evict = new List<string>();
        long totalBytes = 0;
        foreach (var entry in entriesOldestFirst)
        {
            totalBytes = SaturatingAdd(totalBytes, Math.Max(0, effectiveByteSize(entry)));
        }

        int remaining = entriesOldestFirst.Count;

        foreach (var entry in entriesOldestFirst)
        {
            if (remaining <= Math.Max(1, maxEntries) && totalBytes <= maxTotalBytes)
            {
                break;
            }

            if (remaining <= 1 || entry.Id == protectedId || entry.IsPinned)
            {
                continue;
            }

            evict.Add(entry.Id);
            remaining--;

            // Recompute instead of subtracting: the running total is a
            // saturating sum, so subtracting an evicted entry from a
            // saturated total would understate what remains (e.g.
            // MaxValue + 1 + 1 saturates, evicting MaxValue would leave
            // a computed 0 while 2 bytes remain over a 1-byte cap).
            totalBytes = 0;
            foreach (var candidate in entriesOldestFirst)
            {
                if (!evict.Contains(candidate.Id))
                {
                    totalBytes = SaturatingAdd(totalBytes, Math.Max(0, effectiveByteSize(candidate)));
                }
            }
        }

        return evict;
    }

    /// <summary>True when raw index JSON carries the legacy per-entry SHA-256 fingerprint field.</summary>
    internal static bool IndexContainsLegacyFingerprint(string indexJson)
        => indexJson.Contains("sha256", StringComparison.OrdinalIgnoreCase);

    private static long SaturatingAdd(long left, long right)
        => left > long.MaxValue - right ? long.MaxValue : left + right;

    /// <summary>
    /// Entry ids are generated GUIDs; anything else (path separators, dots)
    /// is rejected so an id can never escape the history directory.
    /// </summary>
    internal static bool IsValidId(string? id)
        => id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private byte[]? ReadEncrypted(string id, bool thumbnail)
    {
        if (!IsValidId(id))
        {
            return null;
        }

        // In-process lock only: image files are immutable once written, so
        // the worst cross-process race is a concurrent clear/delete removing
        // the file, which surfaces as a caught IOException -> null. Taking
        // the cross-process mutex here would serialize thumbnail loading
        // behind another process's recording for no safety gain.
        lock (_sync)
        {
            return ReadEncryptedCore(id, thumbnail);
        }
    }

    /// <summary>Decrypts one stored file. Caller must hold <c>_sync</c>.</summary>
    private byte[]? ReadEncryptedCore(string id, bool thumbnail)
    {
        try
        {
            string path = thumbnail ? ThumbnailPath(id) : ImagePath(id);
            if (!File.Exists(path))
            {
                return null;
            }

            // Size cap before reading whole: a tampered/foreign file in
            // the history directory must not OOM the host on List /
            // recovery / thumbnail load. Legitimate ciphertext is at
            // most the store byte cap (image) or a small thumbnail PNG,
            // plus DPAPI overhead.
            long maxCipherBytes = thumbnail
                ? 32L * 1024 * 1024
                : _maxTotalBytes + (1024 * 1024);
            if (new FileInfo(path).Length > maxCipherBytes)
            {
                Log.Warn(
                    $"Snip history entry {id} exceeds the size cap; treating as unreadable.",
                    typeof(ScreenshotHistoryStore));
                return null;
            }

            // Capped stream read, not ReadAllBytes: the length check above
            // is a stat, and a file swapped/grown between it and the read
            // must not turn into an unbounded allocation.
            byte[]? cipher = ReadFileCapped(path, maxCipherBytes);
            if (cipher == null)
            {
                Log.Warn(
                    $"Snip history entry {id} exceeds the size cap; treating as unreadable.",
                    typeof(ScreenshotHistoryStore));
                return null;
            }

            return ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Another machine/user, or a corrupted file: the entry is
            // unreadable, not a reason to crash the history window.
            Log.Warn($"Snip history entry {id} could not be read: {ex.Message}", typeof(ScreenshotHistoryStore));
            return null;
        }
    }

    /// <summary>
    /// Evicts over-cap entries and persists the index before deleting the
    /// evicted files (same safe order as <see cref="Delete"/>).
    /// Caller must hold <c>_sync</c> and the cross-process mutex.
    /// </summary>
    private void PruneAndSave(
        List<ScreenshotHistoryEntry> entries,
        string protectedId,
        long generation,
        int retentionDays,
        DateTimeOffset nowUtc)
    {
        // Legacy single entries over the byte cap go too (the protected,
        // just-recorded entry was already verified within the cap by Add).
        var evictIds = entries
            .Where(e => e.Id != protectedId && !e.IsPinned && EffectiveByteSize(e) > _maxTotalBytes)
            .Select(e => e.Id)
            .ToList();
        evictIds.AddRange(SelectExpiredEvictions(
            entries.Where(e => !evictIds.Contains(e.Id)).ToList(),
            retentionDays,
            nowUtc,
            protectedId));
        var remaining = entries.Where(e => !evictIds.Contains(e.Id)).ToList();
        evictIds.AddRange(SelectEvictions(
            remaining.OrderBy(e => e.CreatedUtc).ToList(),
            MaxEntries,
            _maxTotalBytes,
            protectedId,
            EffectiveByteSize));
        foreach (string evictId in evictIds)
        {
            entries.RemoveAll(e => e.Id == evictId);
        }

        SaveIndex(entries, generation);

        foreach (string evictId in evictIds)
        {
            TryDelete(ImagePath(evictId));
            TryDelete(ThumbnailPath(evictId));
        }
    }

    /// <summary>
    /// Bytes an entry counts against the cap: the larger of the sizes the
    /// index claims and the actual ciphertext file lengths. Caller must
    /// hold <c>_sync</c> and the cross-process mutex, so the files cannot
    /// be replaced mid-measurement by a peer operation.
    /// </summary>
    private long EffectiveByteSize(ScreenshotHistoryEntry entry)
        => Math.Max(
            SaturatingAdd(Math.Max(0, entry.ByteSize), Math.Max(0, entry.ThumbnailByteSize)),
            SaturatingAdd(ActualFileLength(ImagePath(entry.Id)), ActualFileLength(ThumbnailPath(entry.Id))));

    /// <summary>Reads at most <paramref name="maxBytes"/>; null when the file is longer.</summary>
    private static byte[]? ReadFileCapped(string path, long maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                return null;
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static long ActualFileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Removes ciphertext/temp files no index entry references (crash leftovers).
    /// Only our own naming patterns are touched, and only while holding the
    /// store locks, so an in-flight <see cref="Add"/> cannot lose its files.
    /// </summary>
    private void SweepOrphans(List<ScreenshotHistoryEntry> entries)
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return;
            }

            var known = new HashSet<string>(entries.Select(e => e.Id), StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(_directory))
            {
                if (!IsHistoryDataFile(file))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(file);
                if (!known.Contains(stem))
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Snip history orphan sweep failed: {ex.Message}", typeof(ScreenshotHistoryStore));
        }
    }

    private static bool IsHistoryDataFile(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".img", StringComparison.Ordinal)
            || name.EndsWith(".thumb", StringComparison.Ordinal)
            || name.EndsWith(".tmp", StringComparison.Ordinal);
    }

    // ReadFailed: the index exists but could not be read (locked/replaced
    // mid-read). Entries is empty in that case, but callers must not treat
    // it as an empty history: saving or sweeping based on it would wipe
    // the real index / delete every history file over a transient lock.
    private readonly record struct IndexState(
        List<ScreenshotHistoryEntry> Entries,
        long Generation,
        bool ReadFailed = false);

    /// <summary>
    /// Reads the index. Legacy indexes are compatible: unknown fields (the
    /// removed per-entry SHA-256) are ignored by the serializer and a
    /// missing generation reads as 0. When
    /// <paramref name="persistCleanedIndex"/> is set (caller holds
    /// <c>_sync</c> AND the cross-process mutex) and the raw index carries
    /// the legacy fingerprint, the cleaned index is written back
    /// immediately, still under those locks, so the fingerprint is erased
    /// on first contact instead of lingering until some later save; a
    /// failed rewrite only logs — the loaded entries are still returned.
    /// Without the mutex (timeout fallbacks) nothing is written, so a peer
    /// operation cannot be clobbered. Malformed rows and entries over the
    /// reopen pixel caps (recorded by older versions, unopenable) are
    /// dropped; their files become orphans swept by the caller.
    /// </summary>
    private IndexState LoadIndex(bool persistCleanedIndex = false)
    {
        string path = Path.Combine(_directory, IndexFileName);
        string? raw = null;
        try
        {
            if (!File.Exists(path))
            {
                // Missing index with data files present is not an empty
                // history: it is an interrupted recovery (index already
                // quarantined, rebuilt index not yet saved) or a deleted
                // index. Rebuild from the files instead of reporting
                // empty and letting the caller's orphan sweep delete
                // every image. A store with no data files is just new.
                return MissingIndexState(persistCleanedIndex, "index file missing");
            }

            if (new FileInfo(path).Length > MaxIndexBytes)
            {
                return RecoverCorruptIndex(persistCleanedIndex, "index exceeds the size cap");
            }

            raw = File.ReadAllText(path);
            bool legacyFingerprint = IndexContainsLegacyFingerprint(raw);
            var index = JsonSerializer.Deserialize<HistoryIndex>(raw, JsonOptions);
            if (index?.Entries == null)
            {
                // "{}" / "null" where an index should be: same recovery as
                // unparseable JSON when history files exist; a truly empty
                // store just starts empty.
                return MissingIndexState(persistCleanedIndex, "index has no entries array");
            }

            var entries = index.Entries
                .Where(e => e != null && IsValidId(e.Id)
                    && IsWithinPixelLimits(e.PixelWidth, e.PixelHeight)
                    && e.ByteSize >= 0
                    && e.ThumbnailByteSize >= 0)
                .DistinctBy(e => e.Id)
                .Take(MaxEntries * 4)
                .ToList();
            var state = new IndexState(
                entries,
                Math.Max(index.Generation, Interlocked.Read(ref _generationFloor)));
            if (legacyFingerprint && persistCleanedIndex)
            {
                TryRewriteCleanedIndex(state);
            }

            return state;
        }
        catch (JsonException ex)
        {
            return RecoverCorruptIndex(persistCleanedIndex, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Possibly transient (locked/replaced mid-read): never rewrite
            // anything based on a failed read.
            Log.Warn($"Snip history index unreadable, starting empty: {ex.Message}", typeof(ScreenshotHistoryStore));
            return new IndexState([], Interlocked.Read(ref _generationFloor), ReadFailed: true);
        }
    }

    /// <summary>
    /// Corrupt-index recovery. The old behavior — treat as empty — let the
    /// caller's orphan sweep delete every history image over one bad
    /// index. Instead, under the store locks the corrupt index is
    /// quarantined (preserved, never deleted) and entries are rebuilt
    /// from the encrypted files themselves (decrypt, read PNG dimensions,
    /// file time as creation time). Files that cannot be rebuilt
    /// (missing thumbnail, undecryptable, bad header) are moved to the
    /// quarantine subdirectory for manual recovery rather than swept.
    /// Without the locks nothing is touched and the read reports failure,
    /// so callers cannot save/sweep based on a phantom empty history.
    /// </summary>
    private IndexState RecoverCorruptIndex(bool persistCleanedIndex, string reason)
    {
        // The persisted generation died with the index. Rebuilding with
        // the in-memory floor (often 0 in a fresh process) could collide
        // with a generation a queued recording snapshot before a clear
        // whose bump was in the lost index — resurrecting cleared
        // history. Jump to a timestamp-scale generation no pre-recovery
        // snapshot can carry; fresh snapshots read it back normally.
        // Cost: a recording queued before the corruption was discovered
        // (no clear involved) is discarded too — the safe direction.
        long generation = Math.Max(
            Interlocked.Read(ref _generationFloor) + 1,
            DateTime.UtcNow.Ticks);
        if (!persistCleanedIndex)
        {
            Log.Warn(
                $"Snip history index corrupt ({reason}); deferring recovery to a locked operation.",
                typeof(ScreenshotHistoryStore));
            return new IndexState([], generation, ReadFailed: true);
        }

        try
        {
            string path = Path.Combine(_directory, IndexFileName);
            string stamp = DateTime.UtcNow.ToString(
                "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string quarantineIndex = Path.Combine(
                _directory,
                $"index.corrupt-{stamp}-{Guid.NewGuid().ToString("N")[..8]}.json");
            if (File.Exists(path))
            {
                File.Move(path, quarantineIndex);
            }

            var entries = new List<ScreenshotHistoryEntry>();
            foreach (string imageFile in Directory.EnumerateFiles(_directory, "*.img"))
            {
                string id = Path.GetFileNameWithoutExtension(imageFile);
                var entry = IsValidId(id) ? TryRebuildEntry(id) : null;
                if (entry != null)
                {
                    entries.Add(entry);
                }
                else
                {
                    QuarantineDataFile(imageFile);
                    string thumb = ThumbnailPath(id);
                    if (File.Exists(thumb))
                    {
                        QuarantineDataFile(thumb);
                    }
                }
            }

            // Orphan thumbnails whose image is gone cannot be rebuilt.
            foreach (string thumbFile in Directory.EnumerateFiles(_directory, "*.thumb"))
            {
                string id = Path.GetFileNameWithoutExtension(thumbFile);
                if (!entries.Any(e => e.Id == id))
                {
                    QuarantineDataFile(thumbFile);
                }
            }

            var ordered = entries.OrderByDescending(e => e.CreatedUtc).ToList();

            // Entries past the cap are quarantined, not left unindexed
            // for the caller's orphan sweep to delete: recovery must
            // never be the thing that destroys history data.
            foreach (var excess in ordered.Skip(MaxEntries))
            {
                QuarantineDataFile(ImagePath(excess.Id));
                QuarantineDataFile(ThumbnailPath(excess.Id));
            }

            entries = ordered
                .Take(MaxEntries)
                .OrderBy(e => e.CreatedUtc)
                .ToList();
            SaveIndex(entries, generation);
            RaiseGenerationFloor(generation);
            Log.Warn(
                $"Snip history index corrupt ({reason}); quarantined to {quarantineIndex} and rebuilt {entries.Count} entries from files.",
                typeof(ScreenshotHistoryStore));
            return new IndexState(entries, generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Snip history index recovery failed: {ex.Message}", typeof(ScreenshotHistoryStore));
            return new IndexState([], generation, ReadFailed: true);
        }
    }

    private ScreenshotHistoryEntry? TryRebuildEntry(string id)
    {
        byte[]? png = ReadEncryptedCore(id, thumbnail: false);
        byte[]? thumb = ReadEncryptedCore(id, thumbnail: true);
        if (png == null || thumb == null
            || !ImageFileLoader.TryParseHeaderDimensions(png, out long width, out long height)
            || width > int.MaxValue || height > int.MaxValue
            || !IsWithinPixelLimits((int)width, (int)height))
        {
            return null;
        }

        return new ScreenshotHistoryEntry
        {
            Id = id,
            CreatedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(ImagePath(id)), TimeSpan.Zero),
            PixelWidth = (int)width,
            PixelHeight = (int)height,
            ByteSize = png.Length,
            ThumbnailByteSize = thumb.Length,
            Origin = ImageEditOrigin.Capture,
        };
    }

    private void QuarantineDataFile(string file)
    {
        try
        {
            string quarantine = Path.Combine(_directory, QuarantineDirectoryName);
            Directory.CreateDirectory(quarantine);
            string destination = Path.Combine(quarantine, Path.GetFileName(file));
            if (File.Exists(destination))
            {
                destination += "." + Guid.NewGuid().ToString("N")[..8];
            }

            File.Move(file, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in place; the orphan sweep may remove it later, but
            // recovery itself must not fail over one file.
            Log.Warn($"Snip history quarantine move failed for '{file}': {ex.Message}", typeof(ScreenshotHistoryStore));
        }
    }

    /// <summary>
    /// State for a missing/empty index: recover when data files exist,
    /// empty for a genuinely new store, and read-failed when the
    /// directory cannot even be enumerated — reporting empty then would
    /// let the caller's orphan sweep delete every image over a transient
    /// I/O error.
    /// </summary>
    private IndexState MissingIndexState(bool persistCleanedIndex, string reason)
        => HasHistoryDataFiles() switch
        {
            true => RecoverCorruptIndex(persistCleanedIndex, reason),
            false => new IndexState([], Interlocked.Read(ref _generationFloor)),
            null => new IndexState(
                [], Interlocked.Read(ref _generationFloor), ReadFailed: true),
        };

    /// <summary>True/false when known; null when enumeration failed.</summary>
    private bool? HasHistoryDataFiles()
    {
        try
        {
            // Only real image/thumbnail ciphertext counts: a lone .tmp
            // crash leftover is not a history worth recovering.
            return Directory.Exists(_directory)
                && Directory.EnumerateFiles(_directory).Any(file =>
                    file.EndsWith(".img", StringComparison.Ordinal)
                    || file.EndsWith(".thumb", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(
                $"Snip history data-file probe failed: {ex.Message}",
                typeof(ScreenshotHistoryStore));
            return null;
        }
    }

    /// <summary>Best-effort legacy-fingerprint erasure; caller holds both store locks.</summary>
    private void TryRewriteCleanedIndex(IndexState state)
    {
        try
        {
            SaveIndex(state.Entries, state.Generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(
                $"Snip history legacy index cleanup could not be persisted: {ex.Message}",
                typeof(ScreenshotHistoryStore));
        }
    }

    private void SaveIndex(List<ScreenshotHistoryEntry> entries, long generation)
    {
        Directory.CreateDirectory(_directory);
        var index = new HistoryIndex
        {
            Version = IndexVersion,
            Generation = generation,
            Entries = entries.OrderBy(e => e.CreatedUtc).ToList(),
        };
        string json = JsonSerializer.Serialize(index, JsonOptions);
        string path = Path.Combine(_directory, IndexFileName);
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    private bool TryWriteEncrypted(string path, byte[] plaintext)
    {
        byte[] cipher;
        try
        {
            cipher = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            // Never fall back to plaintext screenshots on disk.
            Log.Warn($"Snip history encryption failed, entry dropped: {ex.Message}", typeof(ScreenshotHistoryStore));
            return false;
        }

        string tempPath = path + ".tmp";
        File.WriteAllBytes(tempPath, cipher);
        File.Move(tempPath, path, overwrite: true);
        return true;
    }

    private string ImagePath(string id) => Path.Combine(_directory, id + ".img");

    private string ThumbnailPath(string id) => Path.Combine(_directory, id + ".thumb");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Snip history file delete failed for '{path}': {ex.Message}", typeof(ScreenshotHistoryStore));
        }
    }

    private void RaiseGenerationFloor(long generation)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _generationFloor);
            if (generation <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _generationFloor, generation, current) != current);
    }

    /// <summary>
    /// Acquires the named mutex serializing this directory across processes.
    /// Always taken inside <c>_sync</c> (never the reverse) and released on
    /// the same thread, as <see cref="Mutex"/> requires; operations are
    /// synchronous with no awaits inside, so affinity holds. Returns null
    /// on timeout — callers fail soft instead of blocking a UI thread
    /// behind a wedged peer. An abandoned mutex (peer process died while
    /// holding it) counts as acquired: the index is re-read under the lock
    /// and file orderings above keep a half-finished peer operation safe.
    /// </summary>
    private IDisposable? AcquireCrossProcessLock()
    {
        var mutex = new Mutex(false, _mutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(_crossProcessLockTimeout);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
            Log.Warn(
                "Snip history cross-process lock was abandoned by another process; proceeding.",
                typeof(ScreenshotHistoryStore));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            Log.Warn($"Snip history cross-process lock unavailable: {ex.Message}", typeof(ScreenshotHistoryStore));
            mutex.Dispose();
            return null;
        }

        if (!acquired)
        {
            Log.Warn(
                $"Snip history cross-process lock timed out after {_crossProcessLockTimeout.TotalSeconds:0}s; operation skipped.",
                typeof(ScreenshotHistoryStore));
            mutex.Dispose();
            return null;
        }

        return new CrossProcessLockReleaser(mutex);
    }

    private sealed class CrossProcessLockReleaser : IDisposable
    {
        private Mutex? _mutex;

        public CrossProcessLockReleaser(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            var mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex == null)
            {
                return;
            }

            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException ex)
            {
                // Not owned by this thread — should not happen (acquire and
                // release are on the same synchronous call stack).
                Log.Warn($"Snip history cross-process lock release failed: {ex.Message}", typeof(ScreenshotHistoryStore));
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }

    private static string BuildMutexName(string directory)
    {
        // Per-directory name (hash of the normalized path, not of any image)
        // so independent stores — tests, a relocated profile — never block
        // each other, while every process using the same directory agrees.
        // Local\ scope: history lives in the per-user LocalAppData of one
        // Windows session, which is where PowerToys Run instances run.
        string normalized = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return "Local\\Community.PowerToys.Run.Plugin.Snip.History." + hash[..32];
    }

    private sealed class HistoryIndex
    {
        public int Version { get; set; }

        /// <summary>
        /// Bumped on clear/disable; queued recordings carrying an older
        /// generation discard themselves. Absent in legacy indexes (= 0).
        /// </summary>
        public long Generation { get; set; }

        public List<ScreenshotHistoryEntry> Entries { get; set; } = [];
    }
}
