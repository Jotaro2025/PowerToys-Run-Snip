// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class ExportBeautifierTests
{
    [TestMethod]
    public void LayoutAddsPaddingAndClampsRadius()
    {
        var options = new BeautifyOptions { Padding = 32, CornerRadius = 12 };
        var (outW, outH, offset, radius) = ExportBeautifier.ComputeLayout(800, 600, options);
        Assert.AreEqual(864, outW);
        Assert.AreEqual(664, outH);
        Assert.AreEqual(32, offset);
        Assert.AreEqual(12, radius);

        // Radius never exceeds half the short edge; padding is clamped.
        var clamped = ExportBeautifier.ComputeLayout(
            20,
            10,
            new BeautifyOptions { Padding = 9999, CornerRadius = 64 });
        Assert.AreEqual(256, clamped.Offset);
        Assert.AreEqual(5, clamped.Radius);
    }

    [TestMethod]
    public void OptionsFromSettingsClampAndTransparentBackground()
    {
        var settings = new SnipSettings
        {
            BeautifyPadding = -5,
            BeautifyCornerRadius = 500,
            BeautifyBackgroundColorHex = "",
        };
        var options = BeautifyOptions.FromSettings(settings);
        Assert.AreEqual(0, options.Padding);
        Assert.AreEqual(64, options.CornerRadius);
        Assert.IsNull(options.Background);

        settings.BeautifyBackgroundColorHex = "#112233";
        Assert.AreEqual(Color.FromRgb(0x11, 0x22, 0x33), BeautifyOptions.FromSettings(settings).Background);
    }

    [TestMethod]
    public void ApplyPadsAndPaintsBackground()
    {
        RunOnSta(() =>
        {
            var source = new WriteableBitmap(40, 30, 96, 96, PixelFormats.Bgra32, null);
            byte[] pixels = new byte[40 * 30 * 4];
            for (int i = 0; i < 40 * 30; i++)
            {
                pixels[(i * 4) + 2] = 255; // red
                pixels[(i * 4) + 3] = 255;
            }

            source.WritePixels(new Int32Rect(0, 0, 40, 30), pixels, 40 * 4, 0);

            var options = new BeautifyOptions
            {
                Padding = 10,
                CornerRadius = 6,
                Shadow = true,
                Background = Colors.White,
            };
            var built = ExportBeautifier.Apply(source, options);
            Assert.AreEqual(60, built.PixelWidth);
            Assert.AreEqual(50, built.PixelHeight);

            // Corner of the output is background white; center stays red.
            Assert.AreEqual(Colors.White, Sample(built, 1, 1));
            Assert.AreEqual(Color.FromRgb(255, 0, 0), Sample(built, 30, 25));

            // No-op options return the source untouched.
            var noop = new BeautifyOptions { Padding = 0, CornerRadius = 0, Shadow = false };
            Assert.AreSame(source, ExportBeautifier.Apply(source, noop));
        });
    }

    [TestMethod]
    public void NudgeMoveClampsToBounds()
    {
        var bounds = new Rect(0, 0, 1920, 1080);
        var selection = new Rect(100, 100, 320, 180);
        Assert.AreEqual(
            new Rect(101, 100, 320, 180),
            SelectionGeometry.Nudge(selection, 1, 0, resize: false, AspectRatioMode.Free, bounds));
        Assert.AreEqual(
            new Rect(0, 900, 320, 180),
            SelectionGeometry.Nudge(selection, -500, 5000, resize: false, AspectRatioMode.Free, bounds));
    }

    [TestMethod]
    public void NudgeResizeFreeAndMinimum()
    {
        var bounds = new Rect(0, 0, 1920, 1080);
        var selection = new Rect(100, 100, 320, 180);
        Assert.AreEqual(
            new Rect(100, 100, 321, 180),
            SelectionGeometry.Nudge(selection, 1, 0, resize: true, AspectRatioMode.Free, bounds));
        Assert.AreEqual(
            new Rect(100, 100, 320, 170),
            SelectionGeometry.Nudge(selection, 0, -10, resize: true, AspectRatioMode.Free, bounds));

        // Shrinking stops at the 5-DIP minimum instead of inverting.
        var shrunk = SelectionGeometry.Nudge(
            new Rect(100, 100, 6, 6), -10, 0, resize: true, AspectRatioMode.Free, bounds);
        Assert.AreEqual(new Rect(100, 100, 5, 6), shrunk);
    }

    [TestMethod]
    public void NudgeResizeKeepsAspectRatio()
    {
        var bounds = new Rect(0, 0, 1920, 1080);
        var selection = new Rect(100, 100, 320, 180); // 16:9

        var wider = SelectionGeometry.Nudge(selection, 16, 0, resize: true, AspectRatioMode.SixteenNine, bounds);
        Assert.AreEqual(336, wider.Width, 0.001);
        Assert.AreEqual(189, wider.Height, 0.001);

        var taller = SelectionGeometry.Nudge(selection, 0, 9, resize: true, AspectRatioMode.SixteenNine, bounds);
        Assert.AreEqual(336, taller.Width, 0.001);
        Assert.AreEqual(189, taller.Height, 0.001);

        // Growing into the bounds edge keeps the ratio and stays inside.
        var edge = SelectionGeometry.Nudge(
            new Rect(1600, 900, 320, 180),
            100,
            0,
            resize: true,
            AspectRatioMode.SixteenNine,
            bounds);
        Assert.IsTrue(edge.Right <= bounds.Right + 0.001);
        Assert.IsTrue(edge.Bottom <= bounds.Bottom + 0.001);
        Assert.AreEqual(16.0 / 9.0, edge.Width / edge.Height, 0.001);
    }

    private static Color Sample(BitmapSource bitmap, int x, int y)
    {
        byte[] px = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return Color.FromRgb(px[2], px[1], px[0]);
    }

    private static void RunOnSta(Action action)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
        {
            throw failure;
        }
    }
}
