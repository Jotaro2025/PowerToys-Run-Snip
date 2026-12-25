// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class Round9FeaturesTests
{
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
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "STA test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }

    [TestMethod]
    public void SelectedAnnotationLiveRestylingUpdatesStyleAndIsUndoable()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas { ActiveTool = ToolIds.Select };
            Annotation lastSelected = null;
            canvas.SelectedAnnotationChanged += (_, ann) => lastSelected = ann;

            // Step badge: width change updates both StrokeWidth and Radius.
            canvas.Add(new StepAnnotation
            {
                Kind = AnnotationKind.Step,
                Stroke = Colors.Red,
                StrokeWidth = 2,
                Center = new Point(50, 50),
                Number = 1,
                Radius = 14,
            });
            canvas.Select(0);
            Assert.IsNotNull(lastSelected);
            canvas.CurrentStrokeWidth = 5;
            var step = (StepAnnotation)canvas.Items[0];
            Assert.AreEqual(5, step.StrokeWidth);
            Assert.AreEqual(23, step.Radius);
            Assert.IsTrue(canvas.Undo());
            Assert.AreEqual(14, ((StepAnnotation)canvas.Items[0]).Radius);

            // Text annotation: background toggle updates annotation undoably.
            canvas.Add(new TextAnnotation
            {
                Kind = AnnotationKind.Text,
                Stroke = Colors.Red,
                StrokeWidth = 0,
                Text = "Hello",
                Origin = new Point(10, 10),
                FontSize = 20,
            });
            canvas.Select(1);
            canvas.TextBackgroundColor = Colors.Navy;
            canvas.TextBackgroundOpacity = 0.7;
            canvas.TextBackgroundEnabled = true;
            var text = (TextAnnotation)canvas.Items[1];
            Assert.AreEqual(Colors.Navy, text.BackgroundColor);
            Assert.AreEqual(0.7, text.BackgroundOpacity, 0.001);
            Assert.IsTrue(canvas.Undo());
            Assert.IsNull(((TextAnnotation)canvas.Items[1]).BackgroundColor);

            // Mosaic annotation: effect and block size update undoably.
            canvas.Add(new MosaicAnnotation
            {
                Kind = AnnotationKind.Mosaic,
                Stroke = Colors.Black,
                StrokeWidth = 3,
                Rect = new Rect(0, 0, 40, 40),
                BlockSize = 12,
                Effect = MosaicEffectKind.Pixelate,
            });
            canvas.Select(2);
            canvas.CurrentMosaicEffect = MosaicEffectKind.SolidRedact;
            Assert.AreEqual(MosaicEffectKind.SolidRedact, ((MosaicAnnotation)canvas.Items[2]).Effect);
            canvas.CurrentStrokeWidth = 8;
            Assert.AreEqual(32, ((MosaicAnnotation)canvas.Items[2]).BlockSize);
            Assert.IsTrue(canvas.Undo());
            Assert.AreEqual(12, ((MosaicAnnotation)canvas.Items[2]).BlockSize);
            Assert.IsTrue(canvas.Undo());
            Assert.AreEqual(MosaicEffectKind.Pixelate, ((MosaicAnnotation)canvas.Items[2]).Effect);
        });
    }

    [TestMethod]
    public void ToolbarSyncSelectedAnnotationShowsContextualControls()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest { InitialTool = ToolIds.Select });
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);

            toolbar.SyncSelectedAnnotation(new RectAnnotation
            {
                Kind = AnnotationKind.Rect,
                Stroke = Colors.Blue,
                StrokeWidth = 5,
                Rect = new Rect(0, 0, 20, 20),
            });
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.MosaicPanelVisibility);
            Assert.AreEqual(Colors.Blue, toolbar.CurrentStroke);
            Assert.AreEqual(5, toolbar.CurrentStrokeWidth);

            toolbar.SyncSelectedAnnotation(new MosaicAnnotation
            {
                Kind = AnnotationKind.Mosaic,
                Stroke = Colors.Red,
                StrokeWidth = 3,
                Rect = new Rect(0, 0, 20, 20),
                BlockSize = 12,
                Effect = MosaicEffectKind.SolidRedact,
            });
            Assert.AreEqual(Visibility.Visible, toolbar.MosaicPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);

            toolbar.SyncSelectedAnnotation(new MosaicAnnotation
            {
                Kind = AnnotationKind.Mosaic,
                Stroke = Colors.Red,
                StrokeWidth = 3,
                Rect = new Rect(0, 0, 20, 20),
                BlockSize = 12,
                Effect = MosaicEffectKind.GaussianBlur,
            });
            Assert.AreEqual(Visibility.Collapsed, toolbar.ColorPanelVisibility);

            toolbar.SyncSelectedAnnotation(null);
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);
        });
    }

    [TestMethod]
    public void BitmapTransformHelperRotatesAndFlipsPixelsCorrectly()
    {
        // 2x1 BGRA image: left pixel red (B=0,G=0,R=255,A=255), right pixel blue (B=255,G=0,R=0,A=255).
        byte[] pixels = [0, 0, 255, 255, 255, 0, 0, 255];
        var src = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        src.Freeze();

        var cw = BitmapTransformHelper.TransformBitmap(src, ImageTransformKind.RotateClockwise);
        Assert.AreEqual(1, cw.PixelWidth);
        Assert.AreEqual(2, cw.PixelHeight);
        byte[] cwPx = new byte[8];
        cw.CopyPixels(cwPx, 4, 0);
        Assert.AreEqual(255, cwPx[2]); // top = red
        Assert.AreEqual(255, cwPx[4]); // bottom = blue

        var ccw = BitmapTransformHelper.TransformBitmap(src, ImageTransformKind.RotateCounterClockwise);
        Assert.AreEqual(1, ccw.PixelWidth);
        Assert.AreEqual(2, ccw.PixelHeight);
        byte[] ccwPx = new byte[8];
        ccw.CopyPixels(ccwPx, 4, 0);
        Assert.AreEqual(255, ccwPx[0]); // top = blue
        Assert.AreEqual(255, ccwPx[6]); // bottom = red

        var flipH = BitmapTransformHelper.TransformBitmap(src, ImageTransformKind.FlipHorizontal);
        byte[] fhPx = new byte[8];
        flipH.CopyPixels(fhPx, 8, 0);
        Assert.AreEqual(255, fhPx[0]); // left = blue
        Assert.AreEqual(255, fhPx[6]); // right = red

        var flipV = BitmapTransformHelper.TransformBitmap(src, ImageTransformKind.FlipVertical);
        byte[] fvPx = new byte[8];
        flipV.CopyPixels(fvPx, 8, 0);
        CollectionAssert.AreEqual(pixels, fvPx);
    }

    [TestMethod]
    public void BitmapTransformHelperTransformsAllAnnotationTypes()
    {
        var oldBounds = new Rect(0, 0, 200, 100);
        var newBounds = new Rect(0, 0, 100, 200);
        Annotation[] all =
        [
            new RectAnnotation { Kind = AnnotationKind.Rect, Stroke = Colors.Red, StrokeWidth = 2, Rect = new Rect(10, 20, 40, 20) },
            new EllipseAnnotation { Kind = AnnotationKind.Ellipse, Stroke = Colors.Red, StrokeWidth = 2, Rect = new Rect(10, 20, 40, 20) },
            new HighlightAnnotation { Kind = AnnotationKind.Highlight, Stroke = Colors.Yellow, StrokeWidth = 2, Rect = new Rect(10, 20, 40, 20) },
            new MosaicAnnotation { Kind = AnnotationKind.Mosaic, Stroke = Colors.Black, StrokeWidth = 2, Rect = new Rect(10, 20, 40, 20), BlockSize = 10 },
            new ArrowAnnotation { Kind = AnnotationKind.Arrow, Stroke = Colors.Red, StrokeWidth = 2, Start = new Point(0, 0), End = new Point(200, 100) },
            new LineAnnotation { Kind = AnnotationKind.Line, Stroke = Colors.Red, StrokeWidth = 2, Start = new Point(0, 0), End = new Point(200, 100) },
            new PenAnnotation { Kind = AnnotationKind.Pen, Stroke = Colors.Red, StrokeWidth = 2, Points = [new Point(0, 0), new Point(200, 0)] },
            new StepAnnotation { Kind = AnnotationKind.Step, Stroke = Colors.Red, StrokeWidth = 2, Center = new Point(0, 0), Number = 1, Radius = 14 },
            new TextAnnotation { Kind = AnnotationKind.Text, Stroke = Colors.Red, StrokeWidth = 0, Text = "Hi", Origin = new Point(0, 0), FontSize = 20 },
        ];

        foreach (var item in all)
        {
            var transformed = BitmapTransformHelper.TransformAnnotation(item, oldBounds, newBounds, 1.0, ImageTransformKind.RotateClockwise);
            Assert.IsNotNull(transformed);
            Assert.AreEqual(item.Kind, transformed.Kind);
        }

        // Top-left (0, 0) rotated 90° CW into (100x200) lands at top-right (100, 0).
        var movedStep = (StepAnnotation)BitmapTransformHelper.TransformAnnotation(all[7], oldBounds, newBounds, 1.0, ImageTransformKind.RotateClockwise);
        Assert.AreEqual(100, movedStep.Center.X, 1e-6);
        Assert.AreEqual(0, movedStep.Center.Y, 1e-6);
    }

    [TestMethod]
    public void EditorShortcutsResolveRotateAndFlip()
    {
        Assert.AreEqual(EditorShortcutKind.RotateClockwise, EditorShortcuts.Resolve(Key.R, ModifierKeys.Control).Kind);
        Assert.AreEqual(EditorShortcutKind.RotateCounterClockwise, EditorShortcuts.Resolve(Key.R, ModifierKeys.Control | ModifierKeys.Shift).Kind);
        Assert.AreEqual(EditorShortcutKind.FlipHorizontal, EditorShortcuts.Resolve(Key.H, ModifierKeys.Control).Kind);
        Assert.AreEqual(EditorShortcutKind.FlipVertical, EditorShortcuts.Resolve(Key.H, ModifierKeys.Control | ModifierKeys.Shift).Kind);
    }

    [TestMethod]
    public void ExportBeautifierSupportsGradientPresetsAndShadowIntensity()
    {
        RunOnSta(() =>
        {
            byte[] px = new byte[4 * 4 * 4];
            Array.Fill<byte>(px, 255);
            var source = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, px, 16);
            source.Freeze();

            foreach (var preset in new[]
            {
                BeautifyBackgroundPreset.Ocean,
                BeautifyBackgroundPreset.Sunset,
                BeautifyBackgroundPreset.Aurora,
                BeautifyBackgroundPreset.Lavender,
                BeautifyBackgroundPreset.Graphite,
            })
            {
                var options = new BeautifyOptions
                {
                    Padding = 16,
                    CornerRadius = 4,
                    Shadow = true,
                    ShadowIntensity = 80,
                    BackgroundPreset = preset,
                };
                Assert.IsInstanceOfType<LinearGradientBrush>(ExportBeautifier.CreateBackgroundBrush(options));
                var result = ExportBeautifier.Apply(source, options);
                Assert.AreEqual(36, result.PixelWidth);
                Assert.AreEqual(36, result.PixelHeight);
            }

            var noOp = new BeautifyOptions { Padding = 0, CornerRadius = 0, Shadow = true, ShadowIntensity = 0 };
            Assert.IsTrue(noOp.IsNoOp);
        });
    }

    [TestMethod]
    public void SettingsPersisterRoundTripsNewBeautifyAndHistoryOptions()
    {
        var settings = new SnipSettings
        {
            BeautifyBackgroundPreset = BeautifyBackgroundPreset.Aurora,
            BeautifyShadowIntensity = 75,
            HistoryRetentionDays = 30,
        };
        var patches = SnipSettingsPersister.BuildPatchesFromSettings(settings).ToDictionary(p => p.Key);
        Assert.AreEqual((int)BeautifyBackgroundPreset.Aurora, patches["BeautifyBackgroundPreset"].ComboBoxValue);
        Assert.AreEqual(75, patches["BeautifyShadowIntensity"].NumberValue);
        Assert.AreEqual(30, patches["HistoryRetentionDays"].NumberValue);
    }

    [TestMethod]
    public void PinOpacityFineStepAndNonRecordableOrigin()
    {
        Assert.AreEqual(0.85, PinImageWindow.ApplyOpacity(0.80, 120, fineStep: false), 1e-9);
        Assert.AreEqual(0.81, PinImageWindow.ApplyOpacity(0.80, 120, fineStep: true), 1e-9);
        Assert.AreEqual(0.79, PinImageWindow.ApplyOpacity(0.80, -120, fineStep: true), 1e-9);
        Assert.IsFalse(ScreenshotHistoryStore.IsRecordableOrigin(ImageEditOrigin.Pin));
    }

    [TestMethod]
    public void PinBatchHideAndRestoreWorks()
    {
        RunOnSta(() =>
        {
            byte[] px = new byte[4 * 4 * 4];
            var bmp = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, px, 16);
            bmp.Freeze();

            var pin1 = new PinImageWindow(bmp);
            var pin2 = new PinImageWindow(bmp);
            try
            {
                Assert.IsTrue(PinImageWindow.LivePinCount >= 2);
                Assert.IsTrue(PinImageWindow.HideAllPins(showRestorePill: false) >= 2);
                Assert.IsTrue(PinImageWindow.HiddenPinCount >= 2);
                Assert.IsTrue(PinImageWindow.RestoreAllHiddenPins() >= 2);
                Assert.AreEqual(0, PinImageWindow.HiddenPinCount);
            }
            finally
            {
                pin1.Close();
                pin2.Close();
            }
        });
    }

    [TestMethod]
    public void HistoryPinnedEntriesAreExemptFromEvictionAndAgeRetention()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "snip-hist-r9-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(tempDir);
            byte[] png1 = CreateTinyPng(Colors.Red);
            byte[] png2 = CreateTinyPng(Colors.Green);
            var now = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

            var oldPinned = store.Add(png1, png1, 2, 2, ImageEditOrigin.Capture, now.AddDays(-60));
            var oldNormal = store.Add(png2, png2, 2, 2, ImageEditOrigin.Capture, now.AddDays(-60));
            Assert.IsNotNull(oldPinned);
            Assert.IsNotNull(oldNormal);

            Assert.IsTrue(store.SetPinned(oldPinned.Id, isPinned: true));

            var listed = store.List(retentionDays: 30, nowUtc: now);
            Assert.HasCount(1, listed);
            Assert.AreEqual(oldPinned.Id, listed[0].Id);
            Assert.IsTrue(listed[0].IsPinned);

            var filtered = ScreenshotHistoryFilter.Filter(listed, "收藏", now);
            Assert.HasCount(1, filtered);
            Assert.HasCount(1, ScreenshotHistoryFilter.Filter(listed, "starred", now));

            var expired = ScreenshotHistoryStore.SelectExpiredEvictions(
                [
                    oldPinned with { IsPinned = true },
                    oldNormal with { IsPinned = false },
                ],
                retentionDays: 30,
                nowUtc: now);
            CollectionAssert.AreEqual(new[] { oldNormal.Id }, expired.ToArray());

            var evictions = ScreenshotHistoryStore.SelectEvictions(
                [
                    oldPinned with { IsPinned = true },
                    oldNormal with { IsPinned = false },
                ],
                maxEntries: 1,
                maxTotalBytes: long.MaxValue);
            CollectionAssert.AreEqual(new[] { oldNormal.Id }, evictions.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static byte[] CreateTinyPng(Color color)
    {
        byte[] px = new byte[2 * 2 * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = color.B;
            px[i + 1] = color.G;
            px[i + 2] = color.R;
            px[i + 3] = 255;
        }

        var bmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, px, 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
