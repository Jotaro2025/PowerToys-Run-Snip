// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class ScreenshotHistoryFilterTests
{
    // 16:00 local wall-clock on a fixed date, whatever the machine timezone:
    // entries are built from this instant, so relative-range and local-date
    // matching are deterministic everywhere.
    private static readonly DateTimeOffset Now = new DateTimeOffset(
        2026, 12, 23, 16, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 23)));

    private static ScreenshotHistoryEntry Entry(
        string id,
        DateTimeOffset createdUtc,
        int width = 1920,
        int height = 1080,
        ImageEditOrigin origin = ImageEditOrigin.Capture) => new ScreenshotHistoryEntry
    {
        Id = id,
        CreatedUtc = createdUtc,
        PixelWidth = width,
        PixelHeight = height,
        ByteSize = 1000,
        ThumbnailByteSize = 100,
        Origin = origin,
    };

    private static List<ScreenshotHistoryEntry> Entries() =>
    [
        Entry("today-capture", Now.AddHours(-2)),
        Entry("yesterday-clipboard", Now.AddDays(-1), 800, 600, ImageEditOrigin.Clipboard),
        Entry("last-month-file", Now.AddDays(-40), 4000, 3000, ImageEditOrigin.File),
    ];

    private static string[] Ids(List<ScreenshotHistoryEntry> entries)
        => entries.ConvertAll(e => e.Id).ToArray();

    [TestMethod]
    public void EmptyQueryKeepsEverything()
    {
        CollectionAssert.AreEqual(
            new[] { "today-capture", "yesterday-clipboard", "last-month-file" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "  ", Now)));
        Assert.HasCount(3, ScreenshotHistoryFilter.Filter(Entries(), null, Now));
    }

    [TestMethod]
    public void MatchesDateSizeAndSourceTokens()
    {
        CollectionAssert.AreEqual(
            new[] { "today-capture", "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "2026-12", Now)));
        CollectionAssert.AreEqual(
            new[] { "today-capture" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "1920x1080", Now)));
        CollectionAssert.AreEqual(
            new[] { "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "800", Now)));
        CollectionAssert.AreEqual(
            new[] { "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "clipboard", Now)));
        CollectionAssert.AreEqual(
            new[] { "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "剪贴板", Now)));
        CollectionAssert.AreEqual(
            new[] { "last-month-file" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "文件", Now)));
        CollectionAssert.AreEqual(
            new[] { "today-capture" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "截图", Now)));
    }

    [TestMethod]
    public void MatchesRelativeRangesInBothLanguages()
    {
        CollectionAssert.AreEqual(
            new[] { "today-capture" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "today", Now)));
        CollectionAssert.AreEqual(
            new[] { "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "昨天", Now)));
        CollectionAssert.AreEqual(
            new[] { "today-capture", "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "week", Now)));
        CollectionAssert.AreEqual(
            new[] { "today-capture", "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "本月", Now)));
    }

    [TestMethod]
    public void EveryTokenMustMatch()
    {
        CollectionAssert.AreEqual(
            new[] { "yesterday-clipboard" },
            Ids(ScreenshotHistoryFilter.Filter(Entries(), "clipboard 800x600", Now)));
        Assert.IsEmpty(ScreenshotHistoryFilter.Filter(Entries(), "clipboard 1920", Now));
        Assert.IsEmpty(ScreenshotHistoryFilter.Filter(Entries(), "no-such-thing", Now));
    }
}
