// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-6 export/performance/memory guards: whole-operation export guard,
/// selection materialized once, scroll-stitch caps aligned with history
/// reopen + streaming compose, pin pixel budget, QR scan budget, and
/// mosaic/blur preview downsampling.
/// </summary>
[TestClass]
public class Round6ExportPerfTests
{
    private static void RunOnStaThread(Action action)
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

    [TestMethod]
    public void ExportGuardIsSingleFlightAndInvalidationCancels()
    {
        using var guard = new ExportOperationGuard();
        Assert.IsTrue(guard.TryBegin(out int gen));
        Assert.IsTrue(guard.IsBusy);
        Assert.IsTrue(guard.IsCurrent(gen));
        Assert.IsFalse(guard.TryBegin(out _), "second export must not start");

        var token = guard.Token(gen);
        Assert.IsFalse(token.IsCancellationRequested);

        // Esc: generation goes stale and token cancels, but the guard stays
        // busy until the owner unwinds so nothing else can interleave.
        guard.Invalidate();
        Assert.IsFalse(guard.IsCurrent(gen));
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsTrue(guard.Token(gen).IsCancellationRequested);
        Assert.IsTrue(guard.IsBusy);
        Assert.IsFalse(guard.TryBegin(out _));

        guard.End(gen + 999);
        Assert.IsTrue(guard.IsBusy, "only the owning generation can end it");
        guard.End(gen);
        Assert.IsFalse(guard.IsBusy);

        Assert.IsTrue(guard.TryBegin(out int gen2));
        Assert.AreNotEqual(gen, gen2);
        Assert.IsTrue(guard.IsCurrent(gen2));
        guard.End(gen2);
    }

    [TestMethod]
    public void ExportGuardInvalidateWithoutOperationIsNoOp()
    {
        using var guard = new ExportOperationGuard();
        guard.Invalidate();
        Assert.IsFalse(guard.IsBusy);
        Assert.IsTrue(guard.TryBegin(out int gen));
        guard.End(gen);
    }

    [TestMethod]
    public void PinBudgetEvictsOldestUntilFits()
    {
        var budget = new PinPixelBudget(maxTotalPixels: 100);
        Assert.AreEqual(0, budget.Register(1, 40).Count);
        Assert.AreEqual(0, budget.Register(2, 40).Count);
        var evicted = budget.Register(3, 40);
        CollectionAssert.AreEqual(new long[] { 1 }, (System.Collections.ICollection)evicted);
        Assert.AreEqual(80, budget.TotalPixels);
        Assert.AreEqual(2, budget.Count);

        budget.Unregister(2);
        Assert.AreEqual(40, budget.TotalPixels);
        budget.Unregister(999);
        Assert.AreEqual(40, budget.TotalPixels);
    }

    [TestMethod]
    public void PinBudgetAllowsSingleOversizedPinAlone()
    {
        var budget = new PinPixelBudget(maxTotalPixels: 100);
        budget.Register(1, 60);
        var evicted = budget.Register(2, 500);
        CollectionAssert.AreEqual(new long[] { 1 }, (System.Collections.ICollection)evicted);
        Assert.AreEqual(500, budget.TotalPixels);
        Assert.AreEqual(1, budget.Count);
    }

    [TestMethod]
    public void ScrollCapsAlignWithHistoryReopenLimits()
    {
        // Narrow stitch hits the edge cap; wide stitch hits the pixel cap.
        Assert.AreEqual(
            ImageFileLoader.MaxImageEdge,
            ScrollStitcher.ResolveMaxStitchedHeight(1));
        Assert.AreEqual(
            ImageFileLoader.MaxImagePixels / 10_000,
            ScrollStitcher.ResolveMaxStitchedHeight(10_000));

        int height = ScrollStitcher.ResolveMaxStitchedHeight(3840);
        Assert.IsTrue((long)height * 3840 <= ImageFileLoader.MaxImagePixels);
        Assert.IsTrue(
            ScreenshotHistoryStore.IsWithinPixelLimits(3840, height),
            "a max-size stitch must be reopenable from history");
    }

    [TestMethod]
    public void StreamingStitchMatchesBufferedStitch()
    {
        RunOnStaThread(() =>
        {
            const int width = 32;
            const int tileHeight = 24;
            const int dh = 10;
            using var a = RowGradientTile(width, tileHeight, yOffset: 0);
            using var b = RowGradientTile(width, tileHeight, yOffset: dh);
            var tiles = new List<ScrollTilePixels> { a, b };
            var alignment = ScrollStitcher.AlignTiles(a, b, dh);
            var alignments = new List<ScrollStitcher.TileAlignment> { alignment };

            using var buffered = ScrollStitcher.Stitch(tiles, alignments);
            var plan = ScrollStitcher.PlanStitch(tiles, alignments);
            Assert.AreEqual(buffered.TotalHeight, plan.TotalHeight);
            Assert.AreEqual(buffered.Truncated, plan.Truncated);

            var dest = new WriteableBitmap(plan.Width, plan.TotalHeight, 96, 96, PixelFormats.Bgra32, null);
            for (int i = 0; i < tiles.Count; i++)
            {
                ScrollStitcher.CopyTileRowsToWriteableBitmap(tiles[i], plan.Offsets[i], dest);
            }

            var streamed = new byte[plan.Width * 4 * plan.TotalHeight];
            dest.CopyPixels(streamed, plan.Width * 4, 0);
            CollectionAssert.AreEqual(
                buffered.Pixels.AsSpan(0, streamed.Length).ToArray(),
                streamed);
        });
    }

    [TestMethod]
    public void ComposerMaterializesFrozenSelectionOnce()
    {
        RunOnStaThread(() =>
        {
            var source = new WriteableBitmap(64, 48, 96, 96, PixelFormats.Bgra32, null);
            source.Lock();
            try
            {
                unsafe
                {
                    byte* p = (byte*)source.BackBuffer;
                    for (int y = 0; y < 48; y++)
                    {
                        for (int x = 0; x < 64; x++)
                        {
                            int o = (y * source.BackBufferStride) + (x * 4);
                            p[o + 0] = (byte)x;
                            p[o + 1] = (byte)y;
                            p[o + 2] = 200;
                            p[o + 3] = 255;
                        }
                    }
                }

                source.AddDirtyRect(new Int32Rect(0, 0, 64, 48));
            }
            finally
            {
                source.Unlock();
            }

            var canvas = new AnnotationCanvas();
            var built = SnipExportComposer.BuildResultBitmap(
                source,
                canvas,
                new Rect(10, 8, 20, 16),
                dpiScale: 1.0);
            Assert.AreEqual(20, built.PixelWidth);
            Assert.AreEqual(16, built.PixelHeight);
            Assert.IsTrue(built.IsFrozen, "downstream consumers must not need a snapshot clone");
            Assert.IsFalse(source.IsFrozen, "live source must stay lockable");
            source.Lock();
            source.Unlock();

            var pixels = new byte[20 * 4 * 16];
            built.CopyPixels(pixels, 20 * 4, 0);
            Assert.AreEqual(10, pixels[0]);
            Assert.AreEqual(8, pixels[1]);
            Assert.AreEqual(200, pixels[2]);
        });
    }

    [TestMethod]
    public void QrBudgetBoundsScannedAreaDepthAndTime()
    {
        var budget = new QrAndBarcodeScanner.QrScanBudget(imageArea: 1_000_000);
        Assert.IsTrue(budget.TryConsume(1_000_000, depth: 0, elapsedMs: 0));
        Assert.IsTrue(budget.TryConsume(500_000, depth: 1, elapsedMs: 10));
        Assert.IsTrue(budget.TryConsume(500_000, depth: 1, elapsedMs: 10));
        for (int i = 0; i < 4; i++)
        {
            Assert.IsTrue(budget.TryConsume(500_000, depth: 2, elapsedMs: 10));
        }

        // 4M of 8M used; a full depth-3 level would add 4M more (plus seam
        // overlap) and exceed the 8x budget.
        Assert.IsTrue(budget.TryConsume(500_000, depth: 3, elapsedMs: 10));
        Assert.IsFalse(budget.TryConsume(4_000_000, depth: 3, elapsedMs: 10));
        Assert.IsFalse(budget.TryConsume(1, depth: 4, elapsedMs: 10), "depth cap");

        var timed = new QrAndBarcodeScanner.QrScanBudget(imageArea: 1_000_000);
        Assert.IsTrue(timed.TryConsume(1_000_000, depth: 0, elapsedMs: 99_999),
            "whole-image scan always runs");
        Assert.IsFalse(timed.TryConsume(500_000, depth: 1, elapsedMs: 99_999),
            "subdivision stops after the time cap");

        // Small images keep depth 3 via the area floor.
        var small = new QrAndBarcodeScanner.QrScanBudget(imageArea: 10_000);
        Assert.IsTrue(small.TryConsume(10_000, depth: 0, elapsedMs: 0));
        Assert.IsTrue(small.TryConsume(5_000, depth: 3, elapsedMs: 0));
    }

    [TestMethod]
    public void QrBlankLargeImageFindsNothing()
    {
        const int w = 1600;
        const int h = 1200;
        var bgra = new byte[w * h * 4];
        bgra.AsSpan().Fill(255);
        var results = QrAndBarcodeScanner.ScanBgra(bgra, w, h, w * 4);
        Assert.AreEqual(0, results.Count);
    }

    [TestMethod]
    public void MosaicPreviewFactorCapsPixels()
    {
        Assert.AreEqual(1, MosaicBlocks.ComputePreviewFactor(800, 600));
        Assert.AreEqual(2, MosaicBlocks.ComputePreviewFactor(1920, 1080));
        Assert.AreEqual(4, MosaicBlocks.ComputePreviewFactor(3840, 2160));
        Assert.AreEqual(8, MosaicBlocks.ComputePreviewFactor(7680, 4320));
        int f = MosaicBlocks.ComputePreviewFactor(3840, 2160);
        Assert.IsTrue(
            (long)MosaicBlocks.PreviewDimension(3840, f) * MosaicBlocks.PreviewDimension(2160, f)
                <= MosaicBlocks.MaxPreviewPixels);
        Assert.AreEqual(960, MosaicBlocks.PreviewDimension(3840, 4));
        Assert.AreEqual(961, MosaicBlocks.PreviewDimension(3841, 4));
    }

    [TestMethod]
    public void MosaicPreviewDownsampledFillUsesBlockColors()
    {
        const int w = 32;
        const int h = 32;
        var src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                src[o + 0] = x < 16 ? (byte)10 : (byte)240;
                src[o + 1] = 20;
                src[o + 2] = 30;
                src[o + 3] = 255;
            }
        }

        const int factor = 4;
        int destW = MosaicBlocks.PreviewDimension(w, factor);
        int destH = MosaicBlocks.PreviewDimension(h, factor);
        var dest = new byte[destW * destH * 4];
        MosaicBlocks.FillPreviewDownsampled(
            src, w * 4, w, h, dest, destW * 4, 0, 0, w, h, blockSize: 16, factor);
        Assert.AreEqual(10, dest[0], "left block color");
        Assert.AreEqual(240, dest[(destW - 1) * 4], "right block color");
        Assert.AreEqual(255, dest[3]);
    }

    [TestMethod]
    public void BlurPreviewDownsampledKeepsUniformColor()
    {
        const int w = 64;
        const int h = 64;
        var src = new byte[w * h * 4];
        for (int i = 0; i < src.Length; i += 4)
        {
            src[i + 0] = 50;
            src[i + 1] = 100;
            src[i + 2] = 150;
            src[i + 3] = 255;
        }

        const int factor = 4;
        int destW = MosaicBlocks.PreviewDimension(w, factor);
        int destH = MosaicBlocks.PreviewDimension(h, factor);
        var dest = new byte[destW * destH * 4];
        MosaicBlocks.FillGaussianBlurPreviewDownsampled(
            src, w * 4, w, h, dest, destW * 4, 0, 0, w, h, radius: 8, factor);
        for (int i = 0; i < dest.Length; i += 4)
        {
            Assert.AreEqual(50, dest[i + 0]);
            Assert.AreEqual(100, dest[i + 1]);
            Assert.AreEqual(150, dest[i + 2]);
            Assert.AreEqual(255, dest[i + 3]);
        }
    }

    private static ScrollTilePixels RowGradientTile(int width, int height, int yOffset)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            byte v = (byte)((y + yOffset) * 3 % 251);
            for (int x = 0; x < width; x++)
            {
                int o = (y * stride) + (x * 4);
                pixels[o + 0] = v;
                pixels[o + 1] = (byte)(255 - v);
                pixels[o + 2] = (byte)(x * 5 % 251);
                pixels[o + 3] = 255;
            }
        }

        return new ScrollTilePixels(pixels, width, height, stride);
    }
}
