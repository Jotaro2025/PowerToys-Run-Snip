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

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>One screenshot-history entry (metadata only; image bytes stay encrypted on disk).</summary>
public sealed record ScreenshotHistoryEntry
{
    public required string Id { get; init; }

    /// <summary>When the image was confirmed/saved/copied (UTC).</summary>
    public required DateTimeOffset CreatedUtc { get; init; }

    public required int PixelWidth { get; init; }

    public required int PixelHeight { get; init; }

    /// <summary>Plaintext PNG size of the original image, in bytes.</summary>
    public required long ByteSize { get; init; }

    /// <summary>Plaintext PNG size of the thumbnail, in bytes.</summary>
    public required long ThumbnailByteSize { get; init; }

    /// <summary>SHA-256 of the original PNG, lowercase hex; used for de-duplication.</summary>
    public required string Sha256 { get; init; }

    public required ImageEditOrigin Origin { get; init; }

    /// <summary>Total bytes this entry counts against the history size cap.</summary>
    [JsonIgnore]
    public long TotalByteSize => ByteSize + ThumbnailByteSize;
}

/// <summary>
/// Local screenshot history: the most recent confirmed/saved/copied images,
/// kept so a capture can be reopened, re-edited, copied, saved or pinned
/// after the editor closed.
/// </summary>
/// <remarks>
/// Privacy: a screenshot may contain anything on screen, so history follows
/// the same rules as the translation memory — original and thumbnail PNGs are
/// DPAPI-encrypted (<see cref="DataProtectionScope.CurrentUser"/>) before
/// they touch disk, live only under LocalAppData (never roaming/cloud-synced
/// by the plugin), and are capped at <see cref="MaxEntries"/> entries and
/// <see cref="MaxTotalBytes"/> total, oldest evicted first. If DPAPI
/// encryption fails the entry is dropped rather than written in plaintext.
/// The feature can be disabled and cleared from settings; disabling stops new
/// recording but keeps existing entries until explicitly cleared.
/// Storage layout: <c>index.json</c> (metadata) plus one
/// <c>&lt;id&gt;.img</c> / <c>&lt;id&gt;.thumb</c> ciphertext file per entry.
/// The index is re-read under a lock on every operation (at most 50 entries),
/// so the recorder, history window and settings window always agree.
/// </remarks>
public sealed class ScreenshotHistoryStore
{
    /// <summary>Maximum number of history entries kept.</summary>
    public const int MaxEntries = 50;

    /// <summary>Maximum total plaintext bytes (originals + thumbnails) kept.</summary>
    public const long MaxTotalBytes = 200L * 1024 * 1024;

    private const string IndexFileName = "index.json";
    private const int IndexVersion = 1;

    // Optional DPAPI entropy: scopes ciphertexts to this purpose (distinct
    // from the API-key and translation-memory entropies).
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/ScreenshotHistory/v1");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly string _directory;

    public ScreenshotHistoryStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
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

    /// <summary>
    /// Records an image. An identical image (same SHA-256) already in history
    /// is moved to the front instead of duplicated — re-confirming a reopened
    /// entry unchanged therefore does not flood the list. Returns the entry,
    /// or null when recording failed (the caller treats history as best-effort
    /// and never blocks the capture flow on it).
    /// </summary>
    public ScreenshotHistoryEntry? Add(
        byte[] pngBytes,
        byte[] thumbnailPngBytes,
        int pixelWidth,
        int pixelHeight,
        ImageEditOrigin origin,
        DateTimeOffset? createdUtc = null)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        ArgumentNullException.ThrowIfNull(thumbnailPngBytes);
        if (pngBytes.Length == 0 || pixelWidth <= 0 || pixelHeight <= 0)
        {
            return null;
        }

        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var entries = LoadIndex();
                string hash = ComputeSha256Hex(pngBytes);
                var now = createdUtc ?? DateTimeOffset.UtcNow;

                var existing = entries.FirstOrDefault(e => e.Sha256 == hash);
                if (existing != null)
                {
                    var touched = existing with { CreatedUtc = now, Origin = origin };
                    entries.Remove(existing);
                    entries.Add(touched);
                    PruneAndSave(entries, protectedId: touched.Id);
                    return touched;
                }

                string id = Guid.NewGuid().ToString("N");
                if (!TryWriteEncrypted(ImagePath(id), pngBytes)
                    || !TryWriteEncrypted(ThumbnailPath(id), thumbnailPngBytes))
                {
                    TryDelete(ImagePath(id));
                    TryDelete(ThumbnailPath(id));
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
                    Sha256 = hash,
                    Origin = origin,
                };
                entries.Add(entry);
                PruneAndSave(entries, protectedId: id);
                SweepOrphans(entries);
                return entry;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Snip history record failed: {ex.Message}", typeof(ScreenshotHistoryStore));
                return null;
            }
        }
    }

    /// <summary>All entries, newest first. Entries whose files vanished are dropped.</summary>
    public IReadOnlyList<ScreenshotHistoryEntry> List()
    {
        lock (_sync)
        {
            var entries = LoadIndex()
                .Where(e => File.Exists(ImagePath(e.Id)))
                .OrderByDescending(e => e.CreatedUtc)
                .ToList();
            return entries;
        }
    }

    /// <summary>Number of entries currently stored.</summary>
    public int Count => List().Count;

    /// <summary>Decrypted original PNG bytes, or null when missing/undecryptable.</summary>
    public byte[]? GetImagePng(string id) => ReadEncrypted(id, thumbnail: false);

    /// <summary>Decrypted thumbnail PNG bytes, or null when missing/undecryptable.</summary>
    public byte[]? GetThumbnailPng(string id) => ReadEncrypted(id, thumbnail: true);

    /// <summary>Deletes one entry and its files. Returns true when it existed.</summary>
    public bool Delete(string id)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        lock (_sync)
        {
            var entries = LoadIndex();
            var entry = entries.FirstOrDefault(e => e.Id == id);
            if (entry == null)
            {
                return false;
            }

            entries.Remove(entry);
            TryDelete(ImagePath(id));
            TryDelete(ThumbnailPath(id));
            SaveIndex(entries);
            return true;
        }
    }

    /// <summary>Deletes every entry and file. Returns how many entries were removed.</summary>
    public int Clear()
    {
        lock (_sync)
        {
            int count = LoadIndex().Count;
            try
            {
                if (Directory.Exists(_directory))
                {
                    foreach (string file in Directory.EnumerateFiles(_directory))
                    {
                        TryDelete(file);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Snip history clear failed: {ex.Message}", typeof(ScreenshotHistoryStore));
            }

            return count;
        }
    }

    /// <summary>
    /// Pure eviction policy: given entries oldest-to-newest, returns the ids to
    /// evict (oldest first) so at most <paramref name="maxEntries"/> entries
    /// and <paramref name="maxTotalBytes"/> bytes remain. The newest entry
    /// (and <paramref name="protectedId"/>) is never evicted, even when it
    /// alone exceeds the byte cap — a single huge capture still gets its
    /// history slot, and everything older is dropped around it.
    /// </summary>
    internal static IReadOnlyList<string> SelectEvictions(
        IReadOnlyList<ScreenshotHistoryEntry> entriesOldestFirst,
        int maxEntries,
        long maxTotalBytes,
        string? protectedId = null)
    {
        ArgumentNullException.ThrowIfNull(entriesOldestFirst);
        var evict = new List<string>();
        long totalBytes = entriesOldestFirst.Sum(e => e.TotalByteSize);
        int remaining = entriesOldestFirst.Count;

        foreach (var entry in entriesOldestFirst)
        {
            if (remaining <= Math.Max(1, maxEntries) && totalBytes <= maxTotalBytes)
            {
                break;
            }

            if (remaining <= 1 || entry.Id == protectedId)
            {
                continue;
            }

            evict.Add(entry.Id);
            totalBytes -= entry.TotalByteSize;
            remaining--;
        }

        return evict;
    }

    /// <summary>SHA-256 of <paramref name="bytes"/> as lowercase hex.</summary>
    internal static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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

        lock (_sync)
        {
            try
            {
                string path = thumbnail ? ThumbnailPath(id) : ImagePath(id);
                if (!File.Exists(path))
                {
                    return null;
                }

                byte[] cipher = File.ReadAllBytes(path);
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
    }

    private void PruneAndSave(List<ScreenshotHistoryEntry> entries, string protectedId)
    {
        var oldestFirst = entries.OrderBy(e => e.CreatedUtc).ToList();
        foreach (string evictId in SelectEvictions(oldestFirst, MaxEntries, MaxTotalBytes, protectedId))
        {
            entries.RemoveAll(e => e.Id == evictId);
            TryDelete(ImagePath(evictId));
            TryDelete(ThumbnailPath(evictId));
        }

        SaveIndex(entries);
    }

    /// <summary>
    /// Removes ciphertext/temp files no index entry references (crash leftovers).
    /// Only our own naming patterns are touched, and only while holding the
    /// store lock, so an in-flight <see cref="Add"/> cannot lose its files.
    /// </summary>
    private void SweepOrphans(List<ScreenshotHistoryEntry> entries)
    {
        try
        {
            var known = new HashSet<string>(entries.Select(e => e.Id), StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(_directory))
            {
                string name = Path.GetFileName(file);
                if (name == IndexFileName)
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(name);
                bool ours = name.EndsWith(".img", StringComparison.Ordinal)
                    || name.EndsWith(".thumb", StringComparison.Ordinal)
                    || name.EndsWith(".tmp", StringComparison.Ordinal);
                if (ours && !known.Contains(stem))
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

    private List<ScreenshotHistoryEntry> LoadIndex()
    {
        string path = Path.Combine(_directory, IndexFileName);
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            var index = JsonSerializer.Deserialize<HistoryIndex>(File.ReadAllText(path), JsonOptions);
            if (index?.Entries == null)
            {
                return [];
            }

            // Drop malformed rows (hand-edited / future-format index) instead
            // of trusting ids that could escape the directory.
            return index.Entries.Where(e => IsValidId(e.Id) && e.PixelWidth > 0 && e.PixelHeight > 0).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A corrupt index makes entries unfindable; encrypted orphans are
            // swept on the next Add rather than left behind forever.
            Log.Warn($"Snip history index unreadable, starting empty: {ex.Message}", typeof(ScreenshotHistoryStore));
            return [];
        }
    }

    private void SaveIndex(List<ScreenshotHistoryEntry> entries)
    {
        Directory.CreateDirectory(_directory);
        var index = new HistoryIndex
        {
            Version = IndexVersion,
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

    private sealed class HistoryIndex
    {
        public int Version { get; set; }

        public List<ScreenshotHistoryEntry> Entries { get; set; } = [];
    }
}
