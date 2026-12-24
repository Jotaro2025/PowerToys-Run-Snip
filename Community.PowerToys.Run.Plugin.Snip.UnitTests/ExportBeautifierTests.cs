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
            Assert.IsTrue(built.IsFrozen, "beautified result must be safe to use cross-thread");

            // Corner of the output is background white; center stays red.
            Color corner = Sample(built, 1, 1);
            Assert.IsTrue(
                corner.R >= 248 && corner.G >= 248 && corner.B >= 248,
                $"corner should be background white (shadow edge may tint a step), got {corner}");
            Assert.AreEqual(Color.FromRgb(255, 0, 0), Sample(built, 30, 25));

            // No-op options return the source untouched.
            var noop = new BeautifyOptions { Padding = 0, CornerRadius = 0, Shadow = false };
            Assert.AreSame(source, ExportBeautifier.Apply(source, noop));
        });
    }

    [TestMethod]
    [DataRow(30, 32767, 94, 32831, 12.0)]
    [DataRow(32767, 30, 32831, 94, 12.0)]
    [DataRow(1, 32767, 65, 32831, 0.5)]
    [DataRow(32767, 1, 32831, 65, 0.5)]
    [DataRow(1, 1, 65, 65, 0.5)]
    public void LayoutExtremeAspectRatio(
        int width,
        int height,
        int expectedOutWidth,
        int expectedOutHeight,
        double expectedRadius)
    {
        // Padding applies symmetrically to both axes and the radius clamps
        // to half the short edge, however extreme the aspect ratio is; the
        // long axis is never truncated to fit the short one.
        var options = new BeautifyOptions { Padding = 32, CornerRadius = 12 };
        var (outW, outH, offset, radius) = ExportBeautifier.ComputeLayout(width, height, options);
        Assert.AreEqual(expectedOutWidth, outW);
        Assert.AreEqual(expectedOutHeight, outH);
        Assert.AreEqual(32, offset);
        Assert.AreEqual(expectedRadius, radius, 0.001);
    }

    [TestMethod]
    public void LayoutRejectsInvalidAndOverflowingSizes()
    {
        var options = new BeautifyOptions { Padding = 32, CornerRadius = 12 };
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ExportBeautifier.ComputeLayout(0, 100, options));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ExportBeautifier.ComputeLayout(100, -1, options));

        // Checked arithmetic: padding a near-int.MaxValue edge must throw
        // (caller degrades to the original) instead of wrapping negative.
        Assert.ThrowsExactly<OverflowException>(
            () => ExportBeautifier.ComputeLayout(int.MaxValue, 10, options));
        Assert.ThrowsExactly<OverflowException>(
            () => ExportBeautifier.ComputeLayout(10, int.MaxValue, options));
    }

    [TestMethod]
    public void ShouldApplyNeedsEnabledAndNonNoOpOptions()
    {
        var options = new BeautifyOptions { Padding = 32, CornerRadius = 12, Shadow = true };
        Assert.IsTrue(ExportBeautifier.ShouldApply(enabled: true, options));
        Assert.IsFalse(ExportBeautifier.ShouldApply(enabled: false, options));

        var noop = new BeautifyOptions { Padding = 0, CornerRadius = 0, Shadow = false };
        Assert.IsFalse(ExportBeautifier.ShouldApply(enabled: true, noop));
    }

    [TestMethod]
    public void HistoryStoresUnbeautifiedOriginalWithItsDimensions()
    {
        byte[] original = MakePngHeader(800, 600);
        byte[] beautifiedExport = MakePngHeader(864, 664);

        // Beautification was applied: history gets the original PNG and
        // the original dimensions, not the padded export's.
        Assert.IsTrue(SnipController.TryResolveHistoryImage(
            original, beautifiedExport, exportPixelWidth: 864, exportPixelHeight: 664,
            out byte[] historyPng, out int width, out int height));
        Assert.AreSame(original, historyPng);
        Assert.AreEqual(800, width);
        Assert.AreEqual(600, height);

        // No beautification: the export PNG already is the original.
        Assert.IsTrue(SnipController.TryResolveHistoryImage(
            null, beautifiedExport, exportPixelWidth: 864, exportPixelHeight: 664,
            out historyPng, out width, out height));
        Assert.AreSame(beautifiedExport, historyPng);
        Assert.AreEqual(864, width);
        Assert.AreEqual(664, height);

        // An unmeasurable original fails closed: record nothing rather
        // than the beautified export.
        Assert.IsFalse(SnipController.TryResolveHistoryImage(
            [1, 2, 3], beautifiedExport, exportPixelWidth: 864, exportPixelHeight: 664,
            out _, out _, out _));
    }

    private static byte[] MakePngHeader(int width, int height) =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
        (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
        (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
    ];

    [TestMethod]
    public void ApplyAsyncRendersFrozenResultWithoutFreezingSource()
    {
        RunOnSta(() =>
        {
            var source = CreateRedBitmap(40, 30);
            var options = new BeautifyOptions
            {
                Padding = 10,
                CornerRadius = 6,
                Shadow = true,
                Background = Colors.White,
            };

            // Blocking the STA on the pool render is safe here: ApplyAsync
            // captures no synchronization context, it returns the Task.Run
            // task directly.
            var built = ExportBeautifier.ApplyAsync(source, options).GetAwaiter().GetResult();
            Assert.AreEqual(60, built.PixelWidth);
            Assert.AreEqual(50, built.PixelHeight);
            Assert.IsTrue(built.IsFrozen, "background-rendered result must cross back frozen");
            Assert.IsFalse(source.IsFrozen, "snapshot must not freeze the caller's bitmap");
            Color corner = Sample(built, 1, 1);
            Assert.IsTrue(
                corner.R >= 248 && corner.G >= 248 && corner.B >= 248,
                $"corner should be background white (shadow edge may tint a step), got {corner}");
            Assert.AreEqual(Color.FromRgb(255, 0, 0), Sample(built, 30, 25));

            // No-op options return the source untouched, without a snapshot.
            var noop = new BeautifyOptions { Padding = 0, CornerRadius = 0, Shadow = false };
            Assert.AreSame(
                source,
                ExportBeautifier.ApplyAsync(source, noop).GetAwaiter().GetResult());
        });
    }

    [TestMethod]
    public void ApplyAsyncCroppedChainDoesNotFreezeLiveSource()
    {
        RunOnSta(() =>
        {
            // The editor's export bitmap is often a CroppedBitmap chained to
            // its live WriteableBitmap; freezing that chain directly would
            // break the editor's next Lock(). Clone+Freeze must decouple it.
            var live = CreateRedBitmap(64, 48);
            var cropped = new CroppedBitmap(live, new Int32Rect(2, 2, 30, 40));
            var options = new BeautifyOptions { Padding = 4, CornerRadius = 0, Shadow = false };

            var built = ExportBeautifier.ApplyAsync(cropped, options).GetAwaiter().GetResult();
            Assert.AreEqual(38, built.PixelWidth);
            Assert.AreEqual(48, built.PixelHeight);
            Assert.IsTrue(built.IsFrozen);
            Assert.IsFalse(live.IsFrozen, "beautify snapshot must not freeze the editor source");
            live.Lock();
            live.Unlock();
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

    private static WriteableBitmap CreateRedBitmap(int width, int height)
    {
        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            pixels[(i * 4) + 2] = 255; // red
            pixels[(i * 4) + 3] = 255;
        }

        bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        return bitmap;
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
        // Background: a Join timeout must fail the test, not keep the
        // test host alive on a wedged foreground STA thread.
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }
}
