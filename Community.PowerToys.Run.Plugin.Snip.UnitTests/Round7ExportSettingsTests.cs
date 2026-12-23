// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-7 regression audit of the round-6 export/settings surface:
/// stitch-plan bounds, save-directory/extension handling, GIF frame
/// budget, history search formats and index recovery, settings patch
/// clamping and tolerant parsing, NaN option handling.
/// </summary>
[TestClass]
public sealed class Round7ExportSettingsTests
{
    private sealed class FakeCapture : ICaptureService
    {
        public IReadOnlyList<ScreenInfo> GetScreens() => [];

        public CapturedFrame CaptureScreenPixels(ScreenInfo screen) => null!;

        public WriteableBitmap CaptureScreen(ScreenInfo screen) => null!;

        public CapturedFrame CaptureScreenRectPixels(int physicalX, int physicalY, int width, int height)
            => new CapturedFrame(new byte[width * 4 * height], width, height, width * 4);
    }

    private static ScrollTilePixels Tile(int width, int height)
        => new ScrollTilePixels(new byte[width * 4 * height], width, height, width * 4);

    private static byte[] TinyPng()
        => Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [TestMethod]
    public void StitchPlanClampsCachedAlignmentIntoTileBounds()
    {
        using var first = Tile(4, 10);
        using var second = Tile(4, 10);
        using var third = Tile(4, 10);
        var tiles = new[] { first, second, third };

        // Negative TopSkip used to contribute more rows than the tile
        // holds; an over-height TopSkip contributed a negative count.
        var plan = ScrollStitcher.PlanStitch(
            tiles,
            [
                new ScrollStitcher.TileAlignment(-5, "partial", ScrollStitcher.TileRelation.PartialOverlap),
                new ScrollStitcher.TileAlignment(999, "partial", ScrollStitcher.TileRelation.PartialOverlap),
            ]);

        foreach (var offset in plan.Offsets)
        {
            Assert.IsGreaterThanOrEqualTo(0, offset.TopSkip);
            Assert.IsGreaterThanOrEqualTo(0, offset.RowsContributed);
            Assert.IsLessThanOrEqualTo(10, offset.TopSkip + offset.RowsContributed);
            Assert.IsLessThanOrEqualTo(plan.TotalHeight, offset.DestY + offset.RowsContributed);
        }

        Assert.AreEqual(plan.Offsets.Sum(o => o.RowsContributed), plan.TotalHeight);
    }

    [TestMethod]
    public void CopyTileRowsRejectsOutOfRangeOffset()
    {
        using var tile = Tile(4, 10);
        var dest = new WriteableBitmap(4, 10, 96, 96, PixelFormats.Bgra32, null);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ScrollStitcher.CopyTileRowsToWriteableBitmap(
                tile,
                new ScrollStitcher.StitchOffset { TopSkip = 0, RowsContributed = 2, DestY = 9 },
                dest));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ScrollStitcher.CopyTileRowsToWriteableBitmap(
                tile,
                new ScrollStitcher.StitchOffset { TopSkip = -1, RowsContributed = 2, DestY = 0 },
                dest));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ScrollStitcher.CopyTileRowsToWriteableBitmap(
                tile,
                new ScrollStitcher.StitchOffset { TopSkip = 9, RowsContributed = 2, DestY = 0 },
                dest));
    }

    [TestMethod]
    public void ResolveDirectoryKeepsDriveRoot()
    {
        // Folder-picker result for a drive root must stay rooted instead
        // of degrading to drive-relative "C:" and falling back.
        Assert.AreEqual(@"C:\", ScreenshotFileSaver.ResolveDirectory(@"C:\", @"D:\fallback"));
        Assert.AreEqual(@"C:\shots", ScreenshotFileSaver.ResolveDirectory(@"C:\shots\", @"D:\fallback"));
    }

    [TestMethod]
    public void BuildFileNameWhitelistsExtension()
    {
        Assert.IsTrue(ScreenshotFileSaver.BuildFileName(null, 10, 10, ".jpg").EndsWith(".jpg", StringComparison.Ordinal));
        Assert.IsTrue(ScreenshotFileSaver.BuildFileName(null, 10, 10, ".exe").EndsWith(".png", StringComparison.Ordinal));

        string escaped = ScreenshotFileSaver.BuildFileName(null, 10, 10, @"..\..\evil");
        Assert.IsFalse(escaped.Contains('\\'), escaped);
        Assert.IsTrue(escaped.EndsWith(".png", StringComparison.Ordinal), escaped);
    }

    [TestMethod]
    public void OpenFolderForFileRejectsMissingAndQuotedPaths()
    {
        Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile(null));
        Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile(string.Empty));
        Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile(
            Path.Combine(Path.GetTempPath(), "snip-round7-missing-" + Guid.NewGuid().ToString("N") + ".png")));
        Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile("C:\\shots\\\"quoted\".png"));
    }

    [TestMethod]
    public void GifEffectiveMaxFramesFollowsConfiguredCapWithinBudget()
    {
        var capture = new FakeCapture();

        // 960x540 at the default 300-frame cap used to stop at ~80
        // frames (source-size x 80); the budget now derives from the
        // output frame size and the configured cap, bounded by 256 MB.
        using var medium = new GifRecordingSession(new Int32Rect(0, 0, 960, 540), capture, maxFrames: 300);
        Assert.IsGreaterThan(80, medium.EffectiveMaxFrames);
        Assert.IsLessThanOrEqualTo(300, medium.EffectiveMaxFrames);

        using var small = new GifRecordingSession(new Int32Rect(0, 0, 64, 64), capture, maxFrames: 300);
        Assert.AreEqual(300, small.EffectiveMaxFrames);

        using var large = new GifRecordingSession(
            new Int32Rect(0, 0, 1920, 1080), capture, maxFrames: 300, maxDimension: 1920);
        Assert.IsLessThan(300, large.EffectiveMaxFrames);
        Assert.IsGreaterThanOrEqualTo(1, large.EffectiveMaxFrames);
    }

    [TestMethod]
    public void HistoryFilterMatchesAlternateDateAndSizeFormats()
    {
        var now = new DateTimeOffset(
            2026, 12, 23, 16, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 23)));
        var entries = new List<ScreenshotHistoryEntry>
        {
            new ScreenshotHistoryEntry
            {
                Id = "a",
                CreatedUtc = now.AddHours(-1),
                PixelWidth = 1920,
                PixelHeight = 1080,
                ByteSize = 1000,
                ThumbnailByteSize = 100,
                Origin = ImageEditOrigin.Capture,
            },
        };

        foreach (string query in new[] { "2026/12/23", "12/23", "12月23日", "2026年12月23日", "1920*1080" })
        {
            Assert.HasCount(1, ScreenshotHistoryFilter.Filter(entries, query, now), query);
        }
    }

    [TestMethod]
    public void MissingHistoryIndexRebuildsInsteadOfSweeping()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round7-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(dir);
            byte[] png = TinyPng();
            var entry = store.Add(png, png, 1, 1, ImageEditOrigin.Capture);
            Assert.IsNotNull(entry);

            // Index lost (interrupted recovery, manual deletion): the
            // data files must rebuild the index, not read as empty
            // history that the orphan sweep then deletes.
            File.Delete(Path.Combine(dir, "index.json"));
            var listed = store.List();
            Assert.HasCount(1, listed);
            Assert.AreEqual(entry.Id, listed[0].Id);
            Assert.IsTrue(File.Exists(Path.Combine(dir, entry.Id + ".img")));
            CollectionAssert.AreEqual(png, store.GetImagePng(entry.Id));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void HistoryRecoveryQuarantinesEntriesPastCap()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round7-history-cap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(dir);
            byte[] png = TinyPng();
            var entry = store.Add(png, png, 1, 1, ImageEditOrigin.Capture);
            Assert.IsNotNull(entry);

            // Clone the encrypted pair past MaxEntries, then lose the
            // index: recovery keeps the cap and quarantines the excess
            // instead of leaving it unindexed for the sweep to delete.
            for (int i = 0; i < ScreenshotHistoryStore.MaxEntries; i++)
            {
                string id = Guid.NewGuid().ToString("N");
                File.Copy(Path.Combine(dir, entry.Id + ".img"), Path.Combine(dir, id + ".img"));
                File.Copy(Path.Combine(dir, entry.Id + ".thumb"), Path.Combine(dir, id + ".thumb"));
            }

            File.Delete(Path.Combine(dir, "index.json"));
            Assert.HasCount(ScreenshotHistoryStore.MaxEntries, store.List());
            string quarantine = Path.Combine(dir, ScreenshotHistoryStore.QuarantineDirectoryName);
            Assert.HasCount(1, Directory.GetFiles(quarantine, "*.img"));
            Assert.HasCount(1, Directory.GetFiles(quarantine, "*.thumb"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void SettingsPatchToleratesCommentsAndTrailingCommas()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round7-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            // Hand-edited settings.json: comments/trailing commas are
            // valid for the host's parser and must not be quarantined
            // as corruption (losing every other plugin's settings).
            File.WriteAllText(
                path,
                """
                {
                  // user comment
                  "hostField": 42,
                  "plugins": [
                    {
                      "Id": "7667E8C5E74948F7B2D6B5E7CED60783",
                      "AdditionalOptions": [],
                    },
                  ],
                }
                """);
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Text("SaveDirectory", @"D:\shots")],
                path));
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.AreEqual(42, root["hostField"]!.GetValue<int>());
            Assert.HasCount(0, Directory.GetFiles(dir, "settings.json.corrupt-*.bak"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void SettingsPatchRemovesLowercaseValueVariants()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round7-settings-case-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(
                path,
                """
                {"plugins":[{"Id":"7667E8C5E74948F7B2D6B5E7CED60783","AdditionalOptions":[
                  {"key":"CopyAfterCapture","value":false,"textValue":"stale"}
                ]}]}
                """);
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Bool("CopyAfterCapture", true)],
                path));
            var options = JsonNode.Parse(File.ReadAllText(path))!.AsObject()
                ["plugins"]![0]!["AdditionalOptions"]!.AsArray();
            Assert.HasCount(1, options);
            var option = options[0]!.AsObject();
            Assert.AreEqual("CopyAfterCapture", option["Key"]!.GetValue<string>());
            Assert.IsTrue(option["Value"]!.GetValue<bool>());
            Assert.IsFalse(option.ContainsKey("key"));
            Assert.IsFalse(option.ContainsKey("value"));
            Assert.IsFalse(option.ContainsKey("textValue"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void BuildPatchesClampsNumbersAndNormalizesEnums()
    {
        var settings = new SnipSettings
        {
            CaptureDelayMs = 99999,
            ScrollIntervalMs = 1,
            ScrollMaxTiles = 99999,
            LocalApiPort = 80,
            FirefoxNmtIdleUnloadMinutes = 99999,
            DefaultSaveFormat = (ImageFileFormat)99,
            OcrBackend = (OcrBackendKind)99,
            TranslatorProvider = (TranslatorProvider)99,
        };

        var patches = SnipSettingsPersister.BuildPatchesFromSettings(settings)
            .ToDictionary(p => p.Key, StringComparer.Ordinal);

        Assert.AreEqual(2000d, patches["CaptureDelayMs"].NumberValue);
        Assert.AreEqual(50d, patches["ScrollIntervalMs"].NumberValue);
        Assert.AreEqual(500d, patches["ScrollMaxTiles"].NumberValue);
        Assert.AreEqual(1024d, patches["LocalApiPort"].NumberValue);
        Assert.IsLessThanOrEqualTo(
            (double)FirefoxNmtTranslatorCache.MaxIdleUnloadMinutes,
            patches["FirefoxNmtIdleUnloadMinutes"].NumberValue ?? -1);
        Assert.AreEqual((int)ImageFileFormat.Png, patches["DefaultSaveFormat"].ComboBoxValue);
        Assert.AreEqual((int)OcrBackendKind.Auto, patches["OcrBackend"].ComboBoxValue);
        Assert.AreEqual((int)TranslatorProvider.FirefoxNmt, patches["TranslatorProvider"].ComboBoxValue);

        // Editor-owned hidden options stay out of the settings-window
        // save so a stale draft cannot roll them back.
        Assert.IsFalse(patches.ContainsKey("LastStrokeColorHex"));
        Assert.IsFalse(patches.ContainsKey("LastStrokeWidth"));
    }

    [TestMethod]
    public void ClampOptionKeepsFallbackForNaN()
    {
        Assert.AreEqual(42, Main.ClampOption(double.NaN, 1, 100, 42));
        Assert.AreEqual(1, Main.ClampOption(-5, 1, 100, 42));
        Assert.AreEqual(100, Main.ClampOption(500, 1, 100, 42));
        Assert.AreEqual(100, Main.ClampOption(double.PositiveInfinity, 1, 100, 42));
        Assert.AreEqual(1, Main.ClampOption(double.NegativeInfinity, 1, 100, 42));
    }
}
