// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class RecentColorsTests
{
    [TestMethod]
    public void ParseSkipsInvalidAndDuplicates()
    {
        var colors = RecentColors.Parse("#FF0000, junk, #00ff00,#FF0000,,#12345");
        Assert.HasCount(2, colors);
        Assert.AreEqual(Color.FromRgb(255, 0, 0), colors[0]);
        Assert.AreEqual(Color.FromRgb(0, 255, 0), colors[1]);
        Assert.HasCount(0, RecentColors.Parse(null));
        Assert.HasCount(0, RecentColors.Parse(""));
    }

    [TestMethod]
    public void AddMovesToFrontAndCaps()
    {
        string persisted = RecentColors.Add(null, Color.FromRgb(1, 2, 3));
        Assert.AreEqual("#010203", persisted);

        persisted = RecentColors.Add(persisted, Color.FromRgb(4, 5, 6));
        Assert.AreEqual("#040506,#010203", persisted);

        // Re-picking an existing color moves it to the front, no duplicate.
        persisted = RecentColors.Add(persisted, Color.FromRgb(1, 2, 3));
        Assert.AreEqual("#010203,#040506", persisted);

        for (int i = 0; i < 20; i++)
        {
            persisted = RecentColors.Add(persisted, Color.FromRgb((byte)i, 0, 0));
        }

        Assert.HasCount(RecentColors.MaxCount, RecentColors.Parse(persisted));
    }

    [TestMethod]
    public void HsvRoundTrips()
    {
        foreach (var color in new[]
        {
            Color.FromRgb(238, 32, 77),
            Color.FromRgb(0, 122, 255),
            Color.FromRgb(52, 199, 89),
            Color.FromRgb(255, 255, 255),
            Color.FromRgb(0, 0, 0),
            Color.FromRgb(128, 128, 128),
            Color.FromRgb(12, 34, 56),
        })
        {
            var (h, s, v) = ColorMath.RgbToHsv(color);
            var back = ColorMath.HsvToRgb(h, s, v);
            Assert.AreEqual(color.R, back.R, 1, $"R of {color}");
            Assert.AreEqual(color.G, back.G, 1, $"G of {color}");
            Assert.AreEqual(color.B, back.B, 1, $"B of {color}");
        }
    }

    [TestMethod]
    public void HsvPrimariesAndClamping()
    {
        Assert.AreEqual(Color.FromRgb(255, 0, 0), ColorMath.HsvToRgb(0, 1, 1));
        Assert.AreEqual(Color.FromRgb(0, 255, 0), ColorMath.HsvToRgb(120, 1, 1));
        Assert.AreEqual(Color.FromRgb(0, 0, 255), ColorMath.HsvToRgb(240, 1, 1));
        Assert.AreEqual(Color.FromRgb(255, 0, 0), ColorMath.HsvToRgb(360, 1, 1));
        Assert.AreEqual(Color.FromRgb(255, 255, 255), ColorMath.HsvToRgb(200, 0, 5));
        Assert.AreEqual(Color.FromRgb(0, 0, 0), ColorMath.HsvToRgb(-30, 1, -1));
    }
}
