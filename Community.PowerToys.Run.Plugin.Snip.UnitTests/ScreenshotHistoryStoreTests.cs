// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class ScreenshotHistoryStoreTests
{
    private string _directory;
    private ScreenshotHistoryStore _store;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "SnipHistoryTests_" + Guid.NewGuid().ToString("N"));
        _store = new ScreenshotHistoryStore(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (_directory != null && Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover GUID temp tree: transient AV/indexer locks on
            // the runner must not fail a test that already passed.
        }
    }

    private ScreenshotHistoryEntry AddEntry(int seed, DateTimeOffset createdUtc, int size = 64)
    {
        byte[] png = new byte[size];
        Array.Fill(png, (byte)seed);
        var entry = _store.Add(png, [1, 2, 3], 100, 80, ImageEditOrigin.Capture, createdUtc);
        Assert.IsNotNull(entry);
        return entry;
    }

    [TestMethod]
    public void AddListAndReadBackRoundTrips()
    {
        var now = DateTimeOffset.UtcNow;
        var first = AddEntry(1, now.AddMinutes(-2));
        var second = AddEntry(2, now.AddMinutes(-1));

        var entries = _store.List();
        Assert.HasCount(2, entries);
        Assert.AreEqual(second.Id, entries[0].Id, "newest first");
        Assert.AreEqual(first.Id, entries[1].Id);
        Assert.AreEqual(100, entries[0].PixelWidth);

        byte[] image = _store.GetImagePng(first.Id);
        Assert.IsNotNull(image);
        Assert.HasCount(64, image);
        Assert.AreEqual((byte)1, image[0]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _store.GetThumbnailPng(first.Id));
    }

    [TestMethod]
    public void StoredFilesAreEncryptedNotPlaintext()
    {
        byte[] marker = Encoding.ASCII.GetBytes("PLAINTEXT-SCREENSHOT-MARKER");
        var entry = _store.Add(marker, marker, 10, 10, ImageEditOrigin.Capture);
        Assert.IsNotNull(entry);

        foreach (string file in Directory.EnumerateFiles(_directory, "*.img"))
        {
            byte[] stored = File.ReadAllBytes(file);
            Assert.IsFalse(
                Encoding.ASCII.GetString(stored).Contains("PLAINTEXT-SCREENSHOT-MARKER", StringComparison.Ordinal),
                "history images must be DPAPI-encrypted at rest");
        }

        CollectionAssert.AreEqual(marker, _store.GetImagePng(entry.Id));
    }

    [TestMethod]
    public void IdenticalImageIsMovedToFrontNotDuplicated()
    {
        var now = DateTimeOffset.UtcNow;
        var first = AddEntry(7, now.AddMinutes(-5));
        AddEntry(8, now.AddMinutes(-1));

        // Re-confirming the same image unchanged touches the existing entry.
        var again = AddEntry(7, now);
        Assert.AreEqual(first.Id, again.Id);

        var entries = _store.List();
        Assert.HasCount(2, entries);
        Assert.AreEqual(first.Id, entries[0].Id);
    }

    [TestMethod]
    public void CountCapEvictsOldest()
    {
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < ScreenshotHistoryStore.MaxEntries + 5; i++)
        {
            AddEntry(i + 1, now.AddMinutes(i));
        }

        var entries = _store.List();
        Assert.HasCount(ScreenshotHistoryStore.MaxEntries, entries);

        // The five oldest are gone, files included.
        Assert.AreEqual(now.AddMinutes(5), entries[^1].CreatedUtc);
        Assert.HasCount(
            ScreenshotHistoryStore.MaxEntries,
            Directory.EnumerateFiles(_directory, "*.img").ToList());
    }

    [TestMethod]
    public void DeleteAndClearRemoveFiles()
    {
        var now = DateTimeOffset.UtcNow;
        var first = AddEntry(1, now);
        AddEntry(2, now.AddMinutes(1));

        Assert.IsTrue(_store.Delete(first.Id));
        Assert.IsFalse(_store.Delete(first.Id));
        Assert.HasCount(1, _store.List());
        Assert.IsNull(_store.GetImagePng(first.Id));

        Assert.IsTrue(_store.Clear());
        Assert.HasCount(0, _store.List());

        // Only the (now empty) index remains: it carries the bumped
        // generation that stops queued recordings writing history back.
        var remaining = Directory.EnumerateFiles(_directory).ToList();
        Assert.HasCount(1, remaining);
        Assert.AreEqual("index.json", Path.GetFileName(remaining[0]));
    }

    [TestMethod]
    public void IndexSurvivesNewStoreInstance()
    {
        var entry = AddEntry(3, DateTimeOffset.UtcNow);
        var reopened = new ScreenshotHistoryStore(_directory);
        Assert.HasCount(1, reopened.List());
        Assert.AreEqual(entry.Id, reopened.List()[0].Id);
        Assert.IsNotNull(reopened.GetImagePng(entry.Id));
    }

    [TestMethod]
    public void CorruptIndexQuarantinesInsteadOfDeletingHistory()
    {
        var entry = AddEntry(4, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(_directory, "index.json"), "{ not json");

        // The fake PNG bytes cannot be rebuilt into an entry, so the
        // ciphertext is quarantined for manual recovery — never swept —
        // and the corrupt index itself is preserved alongside.
        Assert.HasCount(0, _store.List());
        Assert.HasCount(0, Directory.EnumerateFiles(_directory, "*.img").ToList());
        Assert.IsTrue(File.Exists(Path.Combine(
            _directory, ScreenshotHistoryStore.QuarantineDirectoryName, entry.Id + ".img")));
        Assert.HasCount(1, Directory.EnumerateFiles(_directory, "index.corrupt-*.json").ToList());

        AddEntry(5, DateTimeOffset.UtcNow);
        Assert.HasCount(1, Directory.EnumerateFiles(_directory, "*.img").ToList());
        Assert.HasCount(1, _store.List());
    }

    [TestMethod]
    public void InvalidIdsCannotEscapeDirectory()
    {
        Assert.IsNull(_store.GetImagePng("../../etc/passwd"));
        Assert.IsNull(_store.GetThumbnailPng("not-an-id"));
        Assert.IsFalse(_store.Delete("../index"));
        Assert.IsTrue(ScreenshotHistoryStore.IsValidId(Guid.NewGuid().ToString("N")));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(Guid.NewGuid().ToString()));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(null));
    }

    [TestMethod]
    public void SelectEvictionsEnforcesByteCapOldestFirst()
    {
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 60),
            MakeEntry("b", byteSize: 60),
            MakeEntry("c", byteSize: 60),
        };

        // 180 total, cap 100: evict a (120 left, still over), then b.
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 100).ToArray());
    }

    [TestMethod]
    public void SelectEvictionsEnforcesCountCap()
    {
        var entries = Enumerable.Range(0, 5).Select(i => MakeEntry("e" + i, byteSize: 1)).ToList();
        CollectionAssert.AreEqual(
            new[] { "e0", "e1", "e2" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 2, maxTotalBytes: long.MaxValue).ToArray());
    }

    [TestMethod]
    public void SelectEvictionsNeverEvictsNewestOrProtected()
    {
        // One huge newest entry alone exceeds the cap: everything older goes,
        // the newest stays.
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("old", byteSize: 10),
            MakeEntry("huge", byteSize: 10_000),
        };
        CollectionAssert.AreEqual(
            new[] { "old" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 100).ToArray());

        // Protected entry in the middle is skipped; eviction continues past it.
        var withProtected = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 60),
            MakeEntry("keep", byteSize: 60),
            MakeEntry("c", byteSize: 60),
        };
        CollectionAssert.AreEqual(
            new[] { "a", "c" },
            ScreenshotHistoryStore.SelectEvictions(
                withProtected,
                maxEntries: 50,
                maxTotalBytes: 100,
                protectedId: "keep").ToArray());
    }

    [TestMethod]
    public void SelectEvictionsKeepsEverythingWithinCaps()
    {
        var entries = new List<ScreenshotHistoryEntry> { MakeEntry("a", 10), MakeEntry("b", 10) };
        Assert.HasCount(
            0,
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 1000).ToList());
    }

    [TestMethod]
    public void OnlyFreshCapturesAreRecorded()
    {
        Assert.IsTrue(ScreenshotHistoryStore.IsRecordableOrigin(ImageEditOrigin.Capture));
        Assert.IsFalse(ScreenshotHistoryStore.IsRecordableOrigin(ImageEditOrigin.Clipboard));
        Assert.IsFalse(ScreenshotHistoryStore.IsRecordableOrigin(ImageEditOrigin.File));
        Assert.IsFalse(ScreenshotHistoryStore.IsRecordableOrigin(ImageEditOrigin.History));

        foreach (var origin in new[] { ImageEditOrigin.Clipboard, ImageEditOrigin.File, ImageEditOrigin.History })
        {
            Assert.IsNull(_store.Add([1, 2, 3], [4], 10, 10, origin), $"{origin} must not be recorded");
        }

        Assert.HasCount(0, _store.List());
    }

    [TestMethod]
    public void EmptyThumbnailIsNotRecorded()
    {
        Assert.IsNull(_store.Add([1, 2, 3], [], 10, 10, ImageEditOrigin.Capture));
        Assert.HasCount(0, _store.List());
    }

    [TestMethod]
    public void OverLimitImagesAreNotRecorded()
    {
        // Same caps as the reopen path (ImageFileLoader): 100 MP total,
        // 32767 px per edge; the boundary itself is still reopenable.
        Assert.IsTrue(ScreenshotHistoryStore.IsWithinPixelLimits(10_000, 10_000));
        Assert.IsTrue(ScreenshotHistoryStore.IsWithinPixelLimits(ImageFileLoader.MaxImageEdge, 1));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(10_001, 10_000));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(ImageFileLoader.MaxImageEdge + 1, 1));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(0, 10));

        // A >100 MP scrolling stitch must not become an unopenable entry.
        Assert.IsNull(_store.Add([1], [2], 2_000, 60_000, ImageEditOrigin.Capture));
        Assert.IsNull(_store.Add([1], [2], ImageFileLoader.MaxImageEdge + 1, 10, ImageEditOrigin.Capture));
        Assert.HasCount(0, _store.List());
        Assert.IsFalse(Directory.Exists(_directory) && Directory.EnumerateFiles(_directory, "*.img").Any());

        // Exactly at the cap still records.
        Assert.IsNotNull(_store.Add([1], [2], 10_000, 10_000, ImageEditOrigin.Capture));
        Assert.HasCount(1, _store.List());
    }

    [TestMethod]
    public void LegacyOverLimitEntryIsDroppedFromList()
    {
        Directory.CreateDirectory(_directory);
        string id = Guid.NewGuid().ToString("N");
        File.WriteAllBytes(Path.Combine(_directory, id + ".img"), [1]);
        File.WriteAllText(
            Path.Combine(_directory, "index.json"),
            $$"""
            {"Version":1,"Entries":[{"Id":"{{id}}","CreatedUtc":"2026-01-01T00:00:00+00:00","PixelWidth":2000,"PixelHeight":60000,"ByteSize":1,"ThumbnailByteSize":0,"Sha256":"deadbeef","Origin":0}]}
            """);

        Assert.HasCount(0, _store.List(), "unopenable legacy entries are not listed");
        Assert.IsFalse(
            File.Exists(Path.Combine(_directory, id + ".img")),
            "listing sweeps the dropped entry's orphan ciphertext");
        Assert.IsFalse(
            File.ReadAllText(Path.Combine(_directory, "index.json")).Contains("Sha256", StringComparison.Ordinal),
            "listing also erases the legacy fingerprint");
    }

    [TestMethod]
    public void IndexStoresNoImageHashAndLegacyIndexStillLoads()
    {
        var entry = AddEntry(9, DateTimeOffset.UtcNow);
        string indexPath = Path.Combine(_directory, "index.json");
        string index = File.ReadAllText(indexPath);
        Assert.IsFalse(index.Contains("Sha256", StringComparison.Ordinal), "index must not carry an image fingerprint");

        // Rewrite as a legacy index (hash field present, no generation):
        // it must still load, and the next save drops the fingerprint.
        string legacy = index.Replace(
            "\"Origin\":0",
            "\"Sha256\":\"0123456789abcdef\",\"Origin\":0",
            StringComparison.Ordinal);
        Assert.AreNotEqual(index, legacy, "test setup: legacy field injected");
        File.WriteAllText(indexPath, legacy);

        var reopened = new ScreenshotHistoryStore(_directory);
        Assert.HasCount(1, reopened.List());
        Assert.AreEqual(entry.Id, reopened.List()[0].Id);

        // The fingerprint is erased proactively by the first locked load
        // (List above), not left on disk until some later save.
        Assert.IsFalse(
            File.ReadAllText(indexPath).Contains("Sha256", StringComparison.Ordinal),
            "loading a legacy index rewrites it without the fingerprint");

        AddEntry(10, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.IsFalse(
            File.ReadAllText(indexPath).Contains("Sha256", StringComparison.Ordinal),
            "saving keeps the index fingerprint-free");
    }

    [TestMethod]
    public void QueuedRecordingIsDiscardedAfterClear()
    {
        AddEntry(1, DateTimeOffset.UtcNow);
        long queuedGeneration = _store.SnapshotGeneration();

        Assert.IsTrue(_store.Clear());

        // The recording queued before the clear must not write history back.
        Assert.IsNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: queuedGeneration));
        Assert.HasCount(0, _store.List());

        // A recording queued after the clear records normally.
        Assert.IsNotNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: _store.SnapshotGeneration()));
        Assert.HasCount(1, _store.List());
    }

    [TestMethod]
    public void QueuedRecordingIsDiscardedAfterInvalidate()
    {
        long queuedGeneration = _store.SnapshotGeneration();
        Assert.IsTrue(_store.InvalidatePendingAdds());

        Assert.IsNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: queuedGeneration));
        Assert.HasCount(0, _store.List());
        Assert.IsNotNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: _store.SnapshotGeneration()));
    }

    [TestMethod]
    public void GenerationSurvivesNewStoreInstance()
    {
        // Cross-process: another instance (process) clearing must invalidate
        // this instance's queued recording via the persisted generation.
        AddEntry(1, DateTimeOffset.UtcNow);
        long queuedGeneration = _store.SnapshotGeneration();

        var other = new ScreenshotHistoryStore(_directory);
        Assert.IsTrue(other.Clear());

        Assert.IsNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: queuedGeneration));
        Assert.HasCount(0, _store.List());
    }

    [TestMethod]
    public void DeleteUpdatesIndexEvenWhenFileIsLocked()
    {
        var entry = AddEntry(3, DateTimeOffset.UtcNow);
        string imagePath = Path.Combine(_directory, entry.Id + ".img");

        using (new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Index first, files second: the entry is gone even though the
            // locked ciphertext cannot be deleted yet.
            Assert.IsTrue(_store.Delete(entry.Id));
            Assert.HasCount(0, _store.List());
            Assert.IsTrue(File.Exists(imagePath), "locked file remains as a sweepable orphan");
        }

        // The next listing sweeps the orphan (no recording needed).
        Assert.HasCount(0, _store.List());
        Assert.IsFalse(File.Exists(imagePath));

        AddEntry(4, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.HasCount(1, Directory.EnumerateFiles(_directory, "*.img").ToList());
    }

    [TestMethod]
    public void ClearUpdatesIndexEvenWhenFileIsLocked()
    {
        var entry = AddEntry(3, DateTimeOffset.UtcNow);
        long queuedGeneration = _store.SnapshotGeneration();
        string imagePath = Path.Combine(_directory, entry.Id + ".img");

        using (new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.IsTrue(_store.Clear());
            Assert.HasCount(0, _store.List());
        }

        Assert.IsNull(_store.Add(
            [7, 7, 7], [1], 10, 10, ImageEditOrigin.Capture, expectedGeneration: queuedGeneration));
    }

    [TestMethod]
    public void CrossProcessLockTimeoutFailsSoft()
    {
        var entry = AddEntry(5, DateTimeOffset.UtcNow);
        var impatient = new ScreenshotHistoryStore(_directory, TimeSpan.FromMilliseconds(200));

        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(false, _store.MutexName);
            mutex.WaitOne();
            acquired.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        try
        {
            Assert.IsTrue(acquired.Wait(TimeSpan.FromSeconds(10)));
            Assert.IsFalse(impatient.Delete(entry.Id), "delete times out instead of blocking");
            Assert.HasCount(0, impatient.List(), "list times out instead of blocking");
            Assert.IsFalse(impatient.Clear(), "clear reports failure on timeout, not a cleared history");
            Assert.IsFalse(
                impatient.InvalidatePendingAdds(),
                "invalidate reports failure when the bump cannot be persisted");
        }
        finally
        {
            release.Set();
            Assert.IsTrue(holder.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        }

        Assert.HasCount(1, _store.List(), "the timed-out clear deleted nothing");
        Assert.IsTrue(_store.Delete(entry.Id), "works again once the peer releases the lock");
    }

    [TestMethod]
    public void AbandonedCrossProcessLockIsRecovered()
    {
        var abandoner = new Thread(() =>
        {
            var mutex = new Mutex(false, _store.MutexName);
            mutex.WaitOne();
            // Exit without releasing: the mutex is abandoned, as when a
            // peer process dies mid-operation.
        });
        abandoner.Start();
        Assert.IsTrue(abandoner.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");

        Assert.IsNotNull(AddEntry(6, DateTimeOffset.UtcNow));
        Assert.HasCount(1, _store.List());
    }

    [TestMethod]
    public void IndexContainsLegacyFingerprintDetectsShaField()
    {
        Assert.IsTrue(ScreenshotHistoryStore.IndexContainsLegacyFingerprint(
            """{"Entries":[{"Sha256":"abc"}]}"""));
        Assert.IsTrue(ScreenshotHistoryStore.IndexContainsLegacyFingerprint(
            """{"Entries":[{"sha256":"abc"}]}"""));
        Assert.IsFalse(ScreenshotHistoryStore.IndexContainsLegacyFingerprint(
            """{"Version":1,"Generation":2,"Entries":[]}"""));
    }

    [TestMethod]
    public void ListSweepsOrphansButKeepsUnrelatedFiles()
    {
        var entry = AddEntry(1, DateTimeOffset.UtcNow);
        string orphanImg = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".img");
        string orphanThumb = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".thumb");
        string orphanTmp = Path.Combine(_directory, "index.json.deadbeef.tmp");
        string unrelated = Path.Combine(_directory, "keep.txt");
        File.WriteAllBytes(orphanImg, [1]);
        File.WriteAllBytes(orphanThumb, [1]);
        File.WriteAllBytes(orphanTmp, [1]);
        File.WriteAllText(unrelated, "not history data");

        Assert.HasCount(1, _store.List());
        Assert.IsFalse(File.Exists(orphanImg), "orphan image swept on List");
        Assert.IsFalse(File.Exists(orphanThumb), "orphan thumbnail swept on List");
        Assert.IsFalse(File.Exists(orphanTmp), "orphan temp swept on List");
        Assert.IsTrue(File.Exists(unrelated), "unrelated files are never touched");
        Assert.IsTrue(File.Exists(Path.Combine(_directory, entry.Id + ".img")));
    }

    [TestMethod]
    public void ClearSweepsOrphansEvenWhenIndexIsEmpty()
    {
        Directory.CreateDirectory(_directory);
        string orphan = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".img");
        File.WriteAllBytes(orphan, [1]);

        Assert.IsTrue(_store.Clear());
        Assert.IsFalse(File.Exists(orphan), "clear removes orphan ciphertext too");
        Assert.HasCount(0, _store.List());
    }

    [TestMethod]
    public void SingleEntryOverByteCapIsNotRecorded()
    {
        var capped = new ScreenshotHistoryStore(_directory, TimeSpan.FromSeconds(5), maxTotalBytes: 10_000);

        // Original + thumbnail alone over the cap: not recorded at all,
        // consistent with the total cap (no single-entry exemption).
        Assert.IsNull(capped.Add(new byte[9_000], new byte[2_000], 100, 80, ImageEditOrigin.Capture));
        Assert.HasCount(0, capped.List());
        Assert.IsFalse(
            Directory.Exists(_directory) && Directory.EnumerateFiles(_directory, "*.img").Any(),
            "an over-cap entry leaves no files behind");

        // Within the cap records normally.
        Assert.IsNotNull(capped.Add(new byte[6_000], new byte[3_000], 100, 80, ImageEditOrigin.Capture));
        Assert.HasCount(1, capped.List());
    }

    [TestMethod]
    public void ListPrunesLegacyEntriesByActualFileSize()
    {
        // Index claims 1 byte per entry; the files are really 6000 bytes
        // each. The 10000-byte cap must be enforced against reality.
        var capped = new ScreenshotHistoryStore(_directory, TimeSpan.FromSeconds(5), maxTotalBytes: 10_000);
        var ids = WriteLegacyEntries(count: 3, claimedByteSize: 1, actualFileBytes: 6_000);

        var entries = capped.List();
        Assert.HasCount(1, entries, "18000 actual bytes over a 10000 cap prunes oldest first");
        Assert.AreEqual(ids[^1], entries[0].Id, "the newest entry survives");
        Assert.IsFalse(File.Exists(Path.Combine(_directory, ids[0] + ".img")));
        Assert.IsFalse(File.Exists(Path.Combine(_directory, ids[1] + ".img")));
        Assert.IsTrue(File.Exists(Path.Combine(_directory, ids[2] + ".img")));
        string index = File.ReadAllText(Path.Combine(_directory, "index.json"));
        Assert.IsFalse(index.Contains(ids[0], StringComparison.Ordinal), "prune is persisted");
        Assert.IsFalse(index.Contains(ids[1], StringComparison.Ordinal), "prune is persisted");
    }

    [TestMethod]
    public void ListPrunesSingleLegacyEntryOverByteCap()
    {
        var capped = new ScreenshotHistoryStore(_directory, TimeSpan.FromSeconds(5), maxTotalBytes: 10_000);
        var ids = WriteLegacyEntries(count: 1, claimedByteSize: 1, actualFileBytes: 15_000);

        Assert.HasCount(0, capped.List(), "a single legacy entry over the cap is pruned, not kept");
        Assert.IsFalse(File.Exists(Path.Combine(_directory, ids[0] + ".img")));
    }

    [TestMethod]
    public void ListPrunesLegacyEntriesOverCountCap()
    {
        var ids = WriteLegacyEntries(
            count: ScreenshotHistoryStore.MaxEntries + 5,
            claimedByteSize: 1,
            actualFileBytes: 1);

        var entries = _store.List();
        Assert.HasCount(ScreenshotHistoryStore.MaxEntries, entries);
        Assert.AreEqual(ids[^1], entries[0].Id, "newest first");
        Assert.AreEqual(ids[5], entries[^1].Id, "the five oldest were pruned");
        Assert.HasCount(
            ScreenshotHistoryStore.MaxEntries,
            Directory.EnumerateFiles(_directory, "*.img").ToList());
    }

    [TestMethod]
    public void SelectEvictionsUsesEffectiveSizesAndSaturates()
    {
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 1),
            MakeEntry("b", byteSize: 1),
            MakeEntry("c", byteSize: 1),
        };

        // Claimed sizes fit, effective (actual) sizes do not.
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(
                entries, maxEntries: 50, maxTotalBytes: 100, protectedId: null, _ => 60).ToArray());

        // Near-long.MaxValue sizes saturate instead of wrapping negative
        // and reading as within cap.
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(
                entries,
                maxEntries: 50,
                maxTotalBytes: 100,
                protectedId: null,
                _ => long.MaxValue / 2).ToArray());
    }

    /// <summary>
    /// Writes a legacy-style index (no generation) plus image files of the
    /// given actual size, oldest first; returns the entry ids.
    /// </summary>
    private List<string> WriteLegacyEntries(int count, long claimedByteSize, int actualFileBytes)
    {
        Directory.CreateDirectory(_directory);
        var ids = new List<string>();
        var rows = new List<string>();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < count; i++)
        {
            string id = Guid.NewGuid().ToString("N");
            ids.Add(id);
            File.WriteAllBytes(Path.Combine(_directory, id + ".img"), new byte[actualFileBytes]);
            string created = start.AddMinutes(i).ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(
                $$"""{"Id":"{{id}}","CreatedUtc":"{{created}}","PixelWidth":100,"PixelHeight":80,"ByteSize":{{claimedByteSize}},"ThumbnailByteSize":0,"Origin":0}""");
        }

        File.WriteAllText(
            Path.Combine(_directory, "index.json"),
            $$"""{"Version":1,"Entries":[{{string.Join(",", rows)}}]}""");
        return ids;
    }

    [TestMethod]
    public void ResolveHistoryEnabledDecisionMatrix()
    {
        // Never set / explicitly off: off.
        Assert.IsFalse(SnipSettingsPersister.ResolveHistoryEnabled(null, migrationDone: false, hasExistingEntries: true));
        Assert.IsFalse(SnipSettingsPersister.ResolveHistoryEnabled(false, migrationDone: false, hasExistingEntries: true));
        Assert.IsFalse(SnipSettingsPersister.ResolveHistoryEnabled(false, migrationDone: true, hasExistingEntries: true));

        // Legacy true (possibly the auto-written old default): kept only
        // when the user actually has history entries.
        Assert.IsFalse(SnipSettingsPersister.ResolveHistoryEnabled(true, migrationDone: false, hasExistingEntries: false));
        Assert.IsTrue(SnipSettingsPersister.ResolveHistoryEnabled(true, migrationDone: false, hasExistingEntries: true));

        // After migration a persisted true is an explicit opt-in.
        Assert.IsTrue(SnipSettingsPersister.ResolveHistoryEnabled(true, migrationDone: true, hasExistingEntries: false));
    }

    [TestMethod]
    public void HistoryDefaultMigrationResolvesAndPersistsMarker()
    {
        // Legacy true, no entries: resolves off and persists decision+marker.
        string path = WriteSettingsFile("""{ "Key": "HistoryEnabled", "Value": true }""");
        try
        {
            var settings = new SnipSettings { HistoryEnabled = true };
            Assert.IsFalse(SnipSettingsPersister.MigrateLegacyHistoryDefault(settings, () => false, path));
            Assert.IsFalse(settings.HistoryEnabled);

            var state = SnipSettingsPersister.ReadPersistedHistoryState(path);
            Assert.IsTrue(state.PluginEntryFound);
            Assert.AreEqual<bool?>(false, state.Enabled);
            Assert.IsTrue(state.MigrationDone);

            // Explicit opt-in after migration sticks even with no entries.
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Bool("HistoryEnabled", true)], path));
            settings.HistoryEnabled = false;
            Assert.IsTrue(SnipSettingsPersister.MigrateLegacyHistoryDefault(settings, () => false, path));
            Assert.IsTrue(settings.HistoryEnabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void HistoryDefaultMigrationKeepsLegacyUserWithEntries()
    {
        string path = WriteSettingsFile("""{ "Key": "HistoryEnabled", "Value": true }""");
        try
        {
            var settings = new SnipSettings { HistoryEnabled = true };
            Assert.IsTrue(SnipSettingsPersister.MigrateLegacyHistoryDefault(settings, () => true, path));
            Assert.IsTrue(settings.HistoryEnabled);
            Assert.IsTrue(SnipSettingsPersister.ReadPersistedHistoryState(path).MigrationDone);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void HistoryDefaultMigrationMissingKeyStaysOff()
    {
        string path = WriteSettingsFile("""{ "Key": "CopyAfterCapture", "Value": true }""");
        try
        {
            // Stale in-memory legacy default must not survive migration.
            var settings = new SnipSettings { HistoryEnabled = true };
            Assert.IsFalse(SnipSettingsPersister.MigrateLegacyHistoryDefault(settings, () => true, path));
            Assert.IsFalse(settings.HistoryEnabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void HistoryDefaultMigrationWithoutPluginEntryTrustsMemory()
    {
        string path = Path.Combine(Path.GetTempPath(), "snip-history-migration-" + Guid.NewGuid().ToString("N") + ".json");
        var settings = new SnipSettings { HistoryEnabled = true };
        Assert.IsTrue(
            SnipSettingsPersister.MigrateLegacyHistoryDefault(settings, () => false, path),
            "no settings file yet: explicit in-memory opt-in is not undone");
        Assert.IsFalse(new SnipSettings().HistoryEnabled, "history is opt-in by default");
    }

    [TestMethod]
    public void SettingsWindowSaveWritesHistoryMarker()
    {
        var patches = SnipSettingsPersister.BuildPatchesFromSettings(new SnipSettings());
        Assert.IsTrue(patches.Any(p => p.Key == "HistoryEnabled" && p.BoolValue == false));
        Assert.IsTrue(patches.Any(p =>
            p.Key == SnipSettingsPersister.HistoryOptInVersionKey
            && p.NumberValue == SnipSettingsPersister.CurrentHistoryOptInVersion));
    }

    private static string WriteSettingsFile(string optionsJson)
    {
        string path = Path.Combine(
            Path.GetTempPath(), "snip-history-migration-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(
            path,
            $$"""
            {"plugins":[{"Id":"{{SnipSettingsPersister.PluginId}}","AdditionalOptions":[{{optionsJson}}]}]}
            """);
        return path;
    }

    [TestMethod]
    public void SelectEvictionsExactAndDegenerateCaps()
    {
        // Empty input and a single over-cap entry evict nothing: the
        // last remaining entry is never evicted by this policy.
        Assert.HasCount(
            0,
            ScreenshotHistoryStore.SelectEvictions(
                new List<ScreenshotHistoryEntry>(), maxEntries: 50, maxTotalBytes: 100).ToList());
        Assert.HasCount(
            0,
            ScreenshotHistoryStore.SelectEvictions(
                new List<ScreenshotHistoryEntry> { MakeEntry("huge", 10_000) },
                maxEntries: 50,
                maxTotalBytes: 100).ToList());

        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 50),
            MakeEntry("b", byteSize: 50),
            MakeEntry("c", byteSize: 50),
        };

        // Exactly at both caps: nothing to evict.
        Assert.HasCount(
            0,
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 3, maxTotalBytes: 150).ToList());

        // A count cap of zero (or negative) still keeps the newest entry.
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 0, maxTotalBytes: long.MaxValue).ToArray());
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: -5, maxTotalBytes: long.MaxValue).ToArray());

        // A zero byte cap evicts everything except the newest.
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 0).ToArray());

        // A protected id that matches nothing changes nothing.
        CollectionAssert.AreEqual(
            new[] { "a" },
            ScreenshotHistoryStore.SelectEvictions(
                entries, maxEntries: 50, maxTotalBytes: 100, protectedId: "missing").ToArray());
    }

    [TestMethod]
    public void SelectEvictionsNegativeEffectiveSizesCountAsZero()
    {
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 1),
            MakeEntry("b", byteSize: 1),
            MakeEntry("c", byteSize: 1),
        };

        // All-negative effective sizes sum to zero: within any cap.
        Assert.HasCount(
            0,
            ScreenshotHistoryStore.SelectEvictions(
                entries, maxEntries: 50, maxTotalBytes: 0, protectedId: null, _ => -100).ToList());

        // A negative size neither offsets the others nor refunds bytes
        // when its entry is evicted.
        var sizes = new Dictionary<string, long> { ["a"] = -50, ["b"] = 60, ["c"] = 60 };
        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(
                entries, maxEntries: 50, maxTotalBytes: 100, protectedId: null, e => sizes[e.Id]).ToArray());
    }

    [TestMethod]
    public void SelectEvictionsCountsThumbnailBytesAndValidatesArguments()
    {
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: 60) with { ThumbnailByteSize = 60 },
            MakeEntry("b", byteSize: 60) with { ThumbnailByteSize = 60 },
        };
        Assert.AreEqual(120, entries[0].TotalByteSize);

        // 240 total against a 200 cap: the thumbnail bytes count too.
        CollectionAssert.AreEqual(
            new[] { "a" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 200).ToArray());

        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => ScreenshotHistoryStore.SelectEvictions(null, maxEntries: 1, maxTotalBytes: 1));
        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => ScreenshotHistoryStore.SelectEvictions(
                entries, maxEntries: 1, maxTotalBytes: 1, protectedId: null, effectiveByteSize: null));
    }

    [TestMethod]
    public void IsValidIdBoundaries()
    {
        Assert.IsTrue(ScreenshotHistoryStore.IsValidId(new string('0', 32)));
        Assert.IsTrue(ScreenshotHistoryStore.IsValidId("0123456789abcdef0123456789abcdef"));

        // Generated ids are lowercase "N" GUIDs: uppercase hex, wrong
        // lengths and non-hex characters are all rejected.
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId("0123456789ABCDEF0123456789ABCDEF"));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(new string('a', 31)));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(new string('a', 33)));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(new string('g', 32)));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(string.Empty));
        Assert.IsFalse(ScreenshotHistoryStore.IsValidId(" " + new string('a', 31)));
    }

    [TestMethod]
    public void PixelLimitAndOriginBoundaries()
    {
        Assert.IsTrue(ScreenshotHistoryStore.IsWithinPixelLimits(ImageFileLoader.MaxImageEdge, 1));
        Assert.IsTrue(ScreenshotHistoryStore.IsWithinPixelLimits(10000, 10000));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(10001, 10000));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(0, 10));
        Assert.IsFalse(ScreenshotHistoryStore.IsWithinPixelLimits(10, -1));
        Assert.IsFalse(ScreenshotHistoryStore.IsRecordableOrigin((ImageEditOrigin)999));
    }

    [TestMethod]
    public void ConstructorRejectsInvalidArguments()
    {
        _ = Assert.ThrowsExactly<ArgumentNullException>(() => new ScreenshotHistoryStore(null));
        _ = Assert.ThrowsExactly<ArgumentException>(() => new ScreenshotHistoryStore("   "));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new ScreenshotHistoryStore(_directory, TimeSpan.FromSeconds(1), maxTotalBytes: 0));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new ScreenshotHistoryStore(_directory, TimeSpan.FromSeconds(1), maxTotalBytes: -1));
    }

    [TestMethod]
    public void IndexContainsLegacyFingerprintBoundaries()
    {
        Assert.IsTrue(ScreenshotHistoryStore.IndexContainsLegacyFingerprint("{\"SHA256\":\"abc\"}"));
        Assert.IsTrue(ScreenshotHistoryStore.IndexContainsLegacyFingerprint("xsha256y"));
        Assert.IsFalse(ScreenshotHistoryStore.IndexContainsLegacyFingerprint(string.Empty));
        Assert.IsFalse(ScreenshotHistoryStore.IndexContainsLegacyFingerprint("{\"Sha25\":\"abc\"}"));
        Assert.IsFalse(ScreenshotHistoryStore.IndexContainsLegacyFingerprint("{\"Sha_256\":\"abc\"}"));
    }

    [TestMethod]
    public void SelectEvictionsSaturatedTotalStillEvictsDownToCap()
    {
        // MaxValue + 1 + 1 saturates; subtracting the evicted MaxValue
        // from the saturated total must not read as "0 bytes remain".
        var entries = new List<ScreenshotHistoryEntry>
        {
            MakeEntry("a", byteSize: long.MaxValue),
            MakeEntry("b", byteSize: 1),
            MakeEntry("c", byteSize: 1),
        };

        CollectionAssert.AreEqual(
            new[] { "a", "b" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 1).ToArray());
    }

    [TestMethod]
    public void TotalByteSizeSaturatesInsteadOfOverflowing()
    {
        var huge = MakeEntry("a", byteSize: long.MaxValue) with { ThumbnailByteSize = 1 };
        Assert.AreEqual(long.MaxValue, huge.TotalByteSize);

        var entries = new List<ScreenshotHistoryEntry> { huge, MakeEntry("b", byteSize: 60) };
        CollectionAssert.AreEqual(
            new[] { "a" },
            ScreenshotHistoryStore.SelectEvictions(entries, maxEntries: 50, maxTotalBytes: 100).ToArray());
    }

    [TestMethod]
    public void ListWithLockedIndexDoesNotSweepHistoryFiles()
    {
        var entry = AddEntry(7, DateTimeOffset.UtcNow);
        string indexPath = Path.Combine(_directory, "index.json");

        using (new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.HasCount(0, _store.List(), "locked index reads as empty");
            Assert.IsTrue(
                File.Exists(Path.Combine(_directory, entry.Id + ".img")),
                "a transient index lock must not sweep history files");
            Assert.IsTrue(File.Exists(Path.Combine(_directory, entry.Id + ".thumb")));
        }

        var recovered = _store.List();
        Assert.HasCount(1, recovered, "history recovers once the lock is gone");
        Assert.AreEqual(entry.Id, recovered[0].Id);
    }

    [TestMethod]
    public void ListWithNullIndexEntryDoesNotThrow()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            Path.Combine(_directory, "index.json"),
            "{\"Version\":1,\"Generation\":0,\"Entries\":[null]}");

        Assert.HasCount(0, _store.List());
    }

    private static ScreenshotHistoryEntry MakeEntry(string id, long byteSize) => new ScreenshotHistoryEntry
    {
        Id = id,
        CreatedUtc = DateTimeOffset.UtcNow,
        PixelWidth = 10,
        PixelHeight = 10,
        ByteSize = byteSize,
        ThumbnailByteSize = 0,
        Origin = ImageEditOrigin.Capture,
    };
}
