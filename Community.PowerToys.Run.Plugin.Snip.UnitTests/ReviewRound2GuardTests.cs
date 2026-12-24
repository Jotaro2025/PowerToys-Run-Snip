// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Pure-logic guards from the round-2 review fixes: repeat-selection
/// pollution, clipboard DIB wrapping / capped reads, STA invoke timeout,
/// pen thinning/decimation, bounded pen/brush caches, pixels-per-DIP
/// normalization, toolbar fit scaling, arrow-key focus exclusion, and
/// annotation drag rollback / undo refusal.
/// </summary>
[TestClass]
public class ReviewRound2GuardTests
{
    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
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

    private static void SetField(object target, string name, object? value)
        => target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private static object? GetField(object target, string name)
        => target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target);

    [TestMethod]
    public void RepeatSelectionOnlyRememberedForRegionCaptures()
    {
        Assert.IsTrue(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.Capture, CaptureKind.Region));
        Assert.IsFalse(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.Capture, CaptureKind.FullScreen));
        Assert.IsFalse(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.Capture, CaptureKind.ActiveWindow));
        Assert.IsFalse(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.Clipboard, CaptureKind.Region));
        Assert.IsFalse(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.File, CaptureKind.Region));
        Assert.IsFalse(SnipController.ShouldRememberLastSelection(
            ImageEditOrigin.History, CaptureKind.Region));
    }

    private static byte[] Dib(int headerSize, int width, int height, int bitCount, uint compression = 0, uint colorsUsed = 0, int extraBytes = 64)
    {
        var dib = new byte[headerSize + extraBytes];
        BitConverter.GetBytes((uint)headerSize).CopyTo(dib, 0);
        if (headerSize == 12)
        {
            BitConverter.GetBytes((ushort)width).CopyTo(dib, 4);
            BitConverter.GetBytes((ushort)height).CopyTo(dib, 6);
            BitConverter.GetBytes((ushort)1).CopyTo(dib, 8);
            BitConverter.GetBytes((ushort)bitCount).CopyTo(dib, 10);
        }
        else
        {
            BitConverter.GetBytes(width).CopyTo(dib, 4);
            BitConverter.GetBytes(height).CopyTo(dib, 8);
            BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);
            BitConverter.GetBytes((ushort)bitCount).CopyTo(dib, 14);
            BitConverter.GetBytes(compression).CopyTo(dib, 16);
            BitConverter.GetBytes(colorsUsed).CopyTo(dib, 32);
        }

        return dib;
    }

    [TestMethod]
    public void WrapClipboardDibAsBmp32Bpp()
    {
        byte[]? bmp = SnipController.WrapClipboardDibAsBmp(Dib(40, 4, 3, 32));
        Assert.IsNotNull(bmp);
        Assert.AreEqual((byte)'B', bmp[0]);
        Assert.AreEqual((byte)'M', bmp[1]);
        Assert.AreEqual(bmp.Length, BitConverter.ToInt32(bmp, 2));
        Assert.AreEqual(14 + 40, BitConverter.ToInt32(bmp, 10));
    }

    [TestMethod]
    public void WrapClipboardDibAsBmpAccountsForPaletteAndBitfields()
    {
        // 8bpp: 256-entry palette (4 bytes each) before the pixels.
        byte[]? paletted = SnipController.WrapClipboardDibAsBmp(
            Dib(40, 4, 3, 8, extraBytes: (256 * 4) + 16));
        Assert.IsNotNull(paletted);
        Assert.AreEqual(14 + 40 + (256 * 4), BitConverter.ToInt32(paletted, 10));

        // BI_BITFIELDS with a 40-byte header: 3 masks before the pixels.
        byte[]? bitfields = SnipController.WrapClipboardDibAsBmp(
            Dib(40, 4, 3, 32, compression: 3));
        Assert.IsNotNull(bitfields);
        Assert.AreEqual(14 + 40 + 12, BitConverter.ToInt32(bitfields, 10));

        // BITMAPCOREHEADER: 3-byte palette entries.
        byte[]? core = SnipController.WrapClipboardDibAsBmp(
            Dib(12, 4, 3, 8, extraBytes: (256 * 3) + 16));
        Assert.IsNotNull(core);
        Assert.AreEqual(14 + 12 + (256 * 3), BitConverter.ToInt32(core, 10));
    }

    [TestMethod]
    public void WrapClipboardDibAsBmpRejectsImplausibleHeaders()
    {
        Assert.IsNull(SnipController.WrapClipboardDibAsBmp([]));
        Assert.IsNull(SnipController.WrapClipboardDibAsBmp(Dib(40, 0, 3, 32)));
        Assert.IsNull(SnipController.WrapClipboardDibAsBmp(Dib(40, 4, 0, 32)));
        Assert.IsNull(SnipController.WrapClipboardDibAsBmp(Dib(16, 4, 3, 32)));

        // Palette claims more bytes than the payload holds.
        Assert.IsNull(SnipController.WrapClipboardDibAsBmp(Dib(40, 4, 3, 8, extraBytes: 8)));
    }

    [TestMethod]
    public void ReadStreamCappedRewindsAndEnforcesCap()
    {
        var stream = new MemoryStream([1, 2, 3, 4, 5]);
        stream.Position = 5;
        var (bytes, error) = SnipController.ReadStreamCapped(stream, cap: 16);
        Assert.AreEqual(ImageLoadError.None, error);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, bytes);

        var (tooBig, tooBigError) = SnipController.ReadStreamCapped(
            new MemoryStream(new byte[100]), cap: 16);
        Assert.IsNull(tooBig);
        Assert.AreEqual(ImageLoadError.TooLarge, tooBigError);
    }

    [TestMethod]
    public void WaitForDispatcherOperationCompletesAndUnwraps()
    {
        SnipController.WaitForDispatcherOperation(
            Task.CompletedTask, TimeSpan.FromSeconds(5), "test", () => false);

        var faulted = Task.FromException(new InvalidOperationException("boom"));
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            SnipController.WaitForDispatcherOperation(
                faulted, TimeSpan.FromSeconds(5), "test", () => false));
        Assert.AreEqual("boom", ex.Message);
    }

    [TestMethod]
    public void WaitForDispatcherOperationTimesOutAndAborts()
    {
        bool abortCalled = false;
        var never = new TaskCompletionSource().Task;
        Assert.ThrowsExactly<TimeoutException>(() =>
            SnipController.WaitForDispatcherOperation(
                never,
                TimeSpan.FromMilliseconds(50),
                "test",
                () =>
                {
                    abortCalled = true;
                    return true;
                }));
        Assert.IsTrue(abortCalled);
    }

    [TestMethod]
    public void PenThinningAndDecimationBoundTheStroke()
    {
        Assert.IsFalse(AnnotationCanvas.ShouldAcceptPenPoint(
            new Point(0, 0), new Point(0.5, 0), minDistance: 1.0));
        Assert.IsTrue(AnnotationCanvas.ShouldAcceptPenPoint(
            new Point(0, 0), new Point(1, 0), minDistance: 1.0));
        Assert.AreEqual(0.75, AnnotationCanvas.InitialPenMinDistance(1), 0.001);
        Assert.AreEqual(2.5, AnnotationCanvas.InitialPenMinDistance(100), 0.001);

        var points = new List<Point>();
        for (int i = 0; i < 100; i++)
        {
            points.Add(new Point(i, i * 2));
        }

        int count = AnnotationCanvas.DecimatePenPoints(points);
        Assert.AreEqual(51, count);
        Assert.AreEqual(new Point(0, 0), points[0]);
        Assert.AreEqual(new Point(99, 198), points[count - 1]);

        // Odd count: exact endpoint survives.
        var odd = new List<Point> { new(0, 0), new(1, 0), new(2, 0), new(3, 0), new(4, 0) };
        Assert.AreEqual(3, AnnotationCanvas.DecimatePenPoints(odd));
        Assert.AreEqual(new Point(4, 0), odd[2]);
    }

    [TestMethod]
    public void BoundedLruCacheEvictsLeastRecentlyUsed()
    {
        var cache = new AnnotationCanvas.BoundedLruCache<string, int>(capacity: 2);
        int factoryCalls = 0;
        int Get(string key) => cache.GetOrAdd(key, k =>
        {
            factoryCalls++;
            return k.Length;
        });

        Assert.AreEqual(1, Get("a"));
        Assert.AreEqual(2, Get("bb"));
        Assert.AreEqual(1, Get("a")); // touch: "bb" is now LRU
        Assert.AreEqual(3, Get("ccc")); // evicts "bb"
        Assert.AreEqual(2, cache.Count);
        int callsBefore = factoryCalls;
        Assert.AreEqual(2, Get("bb")); // was evicted: factory runs again
        Assert.AreEqual(callsBefore + 1, factoryCalls);
        Assert.AreEqual(2, cache.Count);
    }

    [TestMethod]
    public void NormalizePixelsPerDipPrefersActualDensity()
    {
        Assert.AreEqual(1.5, AnnotationCanvas.NormalizePixelsPerDip(1.5, 1.0), 0.001);
        Assert.AreEqual(2.0, AnnotationCanvas.NormalizePixelsPerDip(0, 2.0), 0.001);
        Assert.AreEqual(1.0, AnnotationCanvas.NormalizePixelsPerDip(double.NaN, -1), 0.001);
        Assert.AreEqual(8.0, AnnotationCanvas.NormalizePixelsPerDip(16, 1.0), 0.001);
    }

    [TestMethod]
    public void ToolbarFitScaleShrinksOnlyWhenNeeded()
    {
        Assert.AreEqual(1.0, SnipToolbar.ComputeFitScale(
            new Size(800, 40), new Size(1000, 800)), 0.001);
        Assert.AreEqual(0.5, SnipToolbar.ComputeFitScale(
            new Size(1600, 40), new Size(800, 800)), 0.001);
        Assert.AreEqual(0.5, SnipToolbar.ComputeFitScale(
            new Size(800, 400), new Size(1000, 200)), 0.001);
        Assert.AreEqual(0.35, SnipToolbar.ComputeFitScale(
            new Size(4000, 40), new Size(400, 800)), 0.001);
        Assert.AreEqual(1.0, SnipToolbar.ComputeFitScale(
            new Size(0, 0), new Size(400, 800)), 0.001);
    }

    [TestMethod]
    public void ArrowKeysDoNotStealInteractiveControlFocus()
    {
        RunOnSta(() =>
        {
            Assert.IsTrue(SnipWindow.IsInteractiveControlFocus(new Button()));
            Assert.IsTrue(SnipWindow.IsInteractiveControlFocus(new Slider()));
            Assert.IsTrue(SnipWindow.IsInteractiveControlFocus(new ComboBox()));
            Assert.IsTrue(SnipWindow.IsInteractiveControlFocus(new TextBox()));
            Assert.IsTrue(SnipWindow.IsInteractiveControlFocus(new ToolbarButton()));
            Assert.IsFalse(SnipWindow.IsInteractiveControlFocus(new Border()));
            Assert.IsFalse(SnipWindow.IsInteractiveControlFocus(new AnnotationCanvas()));
            Assert.IsFalse(SnipWindow.IsInteractiveControlFocus(null));
        });
    }

    private static RectAnnotation RectAt(double x)
        => new()
        {
            Kind = AnnotationKind.Rect,
            Stroke = Colors.Red,
            StrokeWidth = 2,
            Rect = new Rect(x, 0, 10, 10),
        };

    [TestMethod]
    public void UndoRedoDeleteRefusedDuringDrag()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas();
            canvas.Add(RectAt(0));
            canvas.Select(0);
            Assert.AreEqual(1, canvas.UndoDepth);

            SetField(canvas, "_dragging", true);
            Assert.IsTrue(canvas.IsDragInProgress);
            Assert.IsFalse(canvas.Undo());
            Assert.IsFalse(canvas.Redo());
            canvas.DeleteSelected();
            Assert.AreEqual(1, canvas.Items.Count);
            Assert.AreEqual(1, canvas.UndoDepth);

            SetField(canvas, "_dragging", false);
            Assert.IsTrue(canvas.Undo());
            Assert.AreEqual(0, canvas.Items.Count);
        });
    }

    [TestMethod]
    public void LostMouseCaptureRollsBackSelectEdit()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas();
            var original = RectAt(0);
            canvas.Items.Add(original);
            canvas.Select(0);

            // Simulate a move drag that has mutated Items live.
            SetField(canvas, "_dragging", true);
            SetField(canvas, "_editSnapshot", original);
            SetField(canvas, "_editIndex", 0);
            SetField(canvas, "_editHandle", AnnotationEditor.HandleKind.Body);
            canvas.Items[0] = RectAt(50);

            var lost = typeof(AnnotationCanvas).GetMethod(
                "OnLostMouseCapture",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            lost.Invoke(canvas, [new MouseEventArgs(Mouse.PrimaryDevice, 0)]);

            Assert.AreSame(original, canvas.Items[0]);
            Assert.IsFalse(canvas.IsDragInProgress);
            Assert.AreEqual(0, canvas.UndoDepth);
        });
    }

    [TestMethod]
    public void FinishDragCommitsPenSnapshotAndSelectModify()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas();
            var points = (List<Point>)GetField(canvas, "_penPoints")!;
            points.Add(new Point(0, 0));
            points.Add(new Point(10, 10));
            var preview = new PenAnnotation
            {
                Kind = AnnotationKind.Pen,
                Stroke = Colors.Red,
                StrokeWidth = 3,
                Points = points,
            };
            SetField(canvas, "_livePenPreview", preview);
            SetField(canvas, "_livePreview", preview);
            SetField(canvas, "_dragging", true);

            var finish = typeof(AnnotationCanvas).GetMethod(
                "FinishDrag",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            finish.Invoke(canvas, [true, new Point(20, 20)]);

            Assert.AreEqual(1, canvas.Items.Count);
            var committed = (PenAnnotation)canvas.Items[0];
            Assert.AreEqual(3, committed.Points.Count);
            Assert.AreEqual(new Point(20, 20), committed.Points[2]);

            // The committed stroke owns its points: clearing the live
            // list (done by FinishDrag) must not empty it.
            Assert.AreEqual(0, points.Count);
            Assert.AreEqual(3, committed.Points.Count);
            Assert.AreEqual(1, canvas.UndoDepth);
        });
    }
}
