// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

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
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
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

        Assert.AreEqual(1, _store.Clear());
        Assert.HasCount(0, _store.List());
        Assert.HasCount(0, Directory.EnumerateFiles(_directory).ToList());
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
    public void CorruptIndexStartsEmptyAndSweepsOrphans()
    {
        AddEntry(4, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(_directory, "index.json"), "{ not json");

        Assert.HasCount(0, _store.List());

        // Next record sweeps the now-orphaned ciphertext instead of leaving
        // undecryptable screenshot blobs behind forever.
        AddEntry(5, DateTimeOffset.UtcNow);
        Assert.HasCount(1, Directory.EnumerateFiles(_directory, "*.img").ToList());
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

    private static ScreenshotHistoryEntry MakeEntry(string id, long byteSize) => new ScreenshotHistoryEntry
    {
        Id = id,
        CreatedUtc = DateTimeOffset.UtcNow,
        PixelWidth = 10,
        PixelHeight = 10,
        ByteSize = byteSize,
        ThumbnailByteSize = 0,
        Sha256 = id,
        Origin = ImageEditOrigin.Capture,
    };
}
