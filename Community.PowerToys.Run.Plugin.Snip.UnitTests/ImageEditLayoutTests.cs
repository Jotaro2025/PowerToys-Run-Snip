// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class ImageEditLayoutTests
{
    [TestMethod]
    public void SmallImageIsCenteredAtNaturalSize()
    {
        // 800x600 image on a 1920x1080 DIP viewport at 100% scaling: 1:1.
        var (rect, pixelsPerDip) = ImageEditLayout.Compute(800, 600, 1920, 1080, 1.0);
        Assert.AreEqual(800, rect.Width, 0.001);
        Assert.AreEqual(600, rect.Height, 0.001);
        Assert.AreEqual((1920 - 800) / 2.0, rect.X, 0.001);
        Assert.AreEqual(1.0, pixelsPerDip, 0.001);
        Assert.IsTrue(rect.Y >= ImageEditLayout.TopMarginDip);
        Assert.IsTrue(rect.Bottom <= 1080 - ImageEditLayout.BottomReserveDip + 0.001);
    }

    [TestMethod]
    public void LargeImageShrinksToFitKeepingOriginalPixelMapping()
    {
        // 6000x4000 photo on 1920x1080: scaled down, but selection DIP width
        // times pixels-per-DIP still equals the original pixel width.
        var (rect, pixelsPerDip) = ImageEditLayout.Compute(6000, 4000, 1920, 1080, 1.0);
        Assert.IsTrue(rect.Width <= 1920 - (2 * ImageEditLayout.SideMarginDip) + 0.001);
        Assert.IsTrue(rect.Height <= 1080 - ImageEditLayout.TopMarginDip - ImageEditLayout.BottomReserveDip + 0.001);
        Assert.AreEqual(6000, rect.Width * pixelsPerDip, 0.01);
        Assert.AreEqual(4000, rect.Height * pixelsPerDip, 0.01);
        Assert.AreEqual(6000.0 / 4000, rect.Width / rect.Height, 0.001);
    }

    [TestMethod]
    public void HighDpiViewportKeepsPhysicalPixelParity()
    {
        // 150% scaling: a 1500px image is 1000 DIP wide at 1:1 physical.
        var (rect, pixelsPerDip) = ImageEditLayout.Compute(1500, 900, 1280, 720, 1.5);
        Assert.IsTrue(rect.Width <= 1000 + 0.001);
        Assert.AreEqual(1500, rect.Width * pixelsPerDip, 0.01);
        Assert.IsTrue(pixelsPerDip >= 1.5);
    }

    [TestMethod]
    public void TinyImageIsNeverUpscaled()
    {
        var (rect, pixelsPerDip) = ImageEditLayout.Compute(16, 16, 1920, 1080, 1.0);
        Assert.AreEqual(16, rect.Width, 0.001);
        Assert.AreEqual(1.0, pixelsPerDip, 0.001);
    }

    [TestMethod]
    public void ComputeRejectsInvalidImageSize()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ImageEditLayout.Compute(0, 100, 1920, 1080, 1.0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ImageEditLayout.Compute(100, -1, 1920, 1080, 1.0));
    }

    [TestMethod]
    public void ClampToBoundsIntersectsSelectionWithImage()
    {
        var image = new Rect(100, 50, 800, 600);
        Assert.AreEqual(
            new Rect(100, 50, 400, 300),
            ImageEditLayout.ClampToBounds(new Rect(0, 0, 500, 350), image));
        Assert.AreEqual(
            new Rect(200, 150, 100, 100),
            ImageEditLayout.ClampToBounds(new Rect(200, 150, 100, 100), image));
        Assert.IsTrue(ImageEditLayout.ClampToBounds(new Rect(0, 0, 50, 50), image).IsEmpty);
    }
}
