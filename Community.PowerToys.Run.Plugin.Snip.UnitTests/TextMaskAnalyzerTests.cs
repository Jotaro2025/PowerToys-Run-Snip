// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TextMaskAnalyzerTests
{
    private const int Width = 220;
    private const int Height = 90;

    [TestMethod]
    public void FlatBackground_ExtractsGlyphMaskAndInkColor()
    {
        var pixels = Fill(Width, Height, 255, 255, 255);
        PaintGlyphBars(pixels, x0: 28, y0: 24, bars: 6, barWidth: 4, barHeight: 20, r: 30, g: 30, b: 30);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 20, 150, 30));

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable, "flat background with glyph bars must produce a usable mask");
        Assert.AreEqual(MaskFillKind.Plane, result.FillKind);
        Assert.IsTrue(result.Background.R > 240, $"background should stay white, got {result.Background}");
        Assert.IsTrue(result.Foreground.R < 80 && result.Foreground.G < 80 && result.Foreground.B < 80, $"ink should stay dark, got {result.Foreground}");
        Assert.AreEqual(1, MaskAt(result, 28, 30), "bar pixel must be masked");
        Assert.AreEqual(0, MaskAt(result, 33, 30), "background pixel between bars must stay untouched");
        Assert.AreEqual(0, MaskAt(result, 21, 21), "box corner background must stay untouched");
        Assert.IsTrue(result.Bounds.Width >= 40, $"mask bounds should span the bars, got {result.Bounds}");
    }

    [TestMethod]
    public void DarkTheme_KeepsWhiteInk()
    {
        var pixels = Fill(Width, Height, 24, 24, 28);
        PaintGlyphBars(pixels, x0: 28, y0: 24, bars: 6, barWidth: 4, barHeight: 20, r: 245, g: 245, b: 245);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 20, 150, 30));

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable);
        Assert.IsTrue(result.Foreground.R > 200 && result.Foreground.G > 200, $"white text on dark must stay white, got {result.Foreground}");
        Assert.IsTrue(result.Background.R < 80, $"dark background must stay dark, got {result.Background}");
        Assert.AreEqual(1, MaskAt(result, 28, 30));
    }

    [TestMethod]
    public void ColoredText_IsPreservedInsteadOfBlackWhite()
    {
        var pixels = Fill(Width, Height, 255, 255, 255);
        PaintGlyphBars(pixels, x0: 28, y0: 24, bars: 6, barWidth: 5, barHeight: 20, r: 220, g: 30, b: 30);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 20, 150, 30));

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable);
        Assert.IsTrue(
            result.Foreground.R > 170 && result.Foreground.G < 100 && result.Foreground.B < 100,
            $"red text must keep its color, got {result.Foreground}");
    }

    [TestMethod]
    public void PlateBackground_UsesPlateColorAndKeepsPlatePixels()
    {
        // Page white, light-grey pill slightly larger than the box, dark glyphs inside.
        var pixels = Fill(Width, Height, 255, 255, 255);
        FillRect(pixels, 16, 16, 184, 64, 220, 220, 220);
        PaintGlyphBars(pixels, x0: 40, y0: 30, bars: 5, barWidth: 5, barHeight: 18, r: 40, g: 40, b: 40);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 24, 160, 32));

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable);
        Assert.IsTrue(
            Math.Abs(result.Background.R - 220) <= 4,
            $"local background should be the pill colour, got {result.Background}");
        Assert.AreEqual(MaskFillKind.Solid, result.FillKind);
        Assert.AreEqual(1, MaskAt(result, 40, 36), "glyph pixel must be masked");
        Assert.AreEqual(0, MaskAt(result, 25, 27), "pill pixel without ink must stay untouched");
    }

    [TestMethod]
    public void GradientBackground_FitsPlaneAndKeepsInk()
    {
        var pixels = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                byte v = (byte)Math.Clamp(x * 255 / (Width - 1), 0, 255);
                int i = ((y * Width) + x) * 4;
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }

        PaintGlyphBars(pixels, x0: 45, y0: 25, bars: 7, barWidth: 4, barHeight: 20, r: 10, g: 10, b: 10);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(40, 20, 140, 30));

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable);
        Assert.AreEqual(MaskFillKind.Plane, result.FillKind);
        Assert.AreEqual(1, MaskAt(result, 45, 30), "glyph over the dark end must be masked");
        Assert.AreEqual(1, MaskAt(result, 45 + (6 * 8), 30), "glyph over the bright end must be masked");
        Assert.AreEqual(0, MaskAt(result, 50, 22), "gradient background must not be masked");
    }

    [TestMethod]
    public void NoiseBackground_FallsBackToInpaintOrRejects()
    {
        var random = new Random(7);
        var pixels = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                byte v = (byte)Math.Clamp(120 + random.Next(-60, 61), 0, 255);
                int i = ((y * Width) + x) * 4;
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }

        PaintGlyphBars(pixels, x0: 45, y0: 25, bars: 7, barWidth: 6, barHeight: 20, r: 0, g: 0, b: 0);

        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(40, 20, 140, 30));

        Assert.IsTrue(
            result == null || !result.IsUsable || result.FillKind == MaskFillKind.Inpaint,
            "texture backgrounds must not be reconstructed with a flat plane fill");
    }

    [TestMethod]
    public void NoInk_IsNotUsable()
    {
        var pixels = Fill(Width, Height, 255, 255, 255);
        var result = TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 20, 150, 30));

        Assert.IsNotNull(result);
        Assert.IsFalse(result.IsUsable, "an empty box must not produce a glyph mask");
        Assert.AreEqual(0, result.MaskPixelCount);
    }

    [TestMethod]
    public void TinyBox_ReturnsNull()
    {
        var pixels = Fill(Width, Height, 255, 255, 255);
        Assert.IsNull(TextMaskAnalyzer.TryBuild(pixels, Width * 4, Width, Height, new Rect(20, 20, 4, 4)));
    }

    private static int MaskAt(TextMaskResult result, int x, int y)
    {
        int localX = x - result.Left;
        int localY = y - result.Top;
        Assert.IsTrue(localX >= 0 && localX < result.Width && localY >= 0 && localY < result.Height);
        return result.Mask[(localY * result.Width) + localX];
    }

    private static byte[] Fill(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }

        return pixels;
    }

    private static void FillRect(byte[] pixels, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        int stride = Width * 4;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * stride) + (x * 4);
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
    }

    [TestMethod]
    public void FilterRingOutliers_DropsBorderOutliers()
    {
        var ring = new List<BackgroundSample>();
        for (int i = 0; i < 40; i++)
        {
            ring.Add(new BackgroundSample(i, 10, 240, 240, 240));
        }

        // Add 4 dark border pixels touching the ring.
        for (int i = 0; i < 4; i++)
        {
            ring.Add(new BackgroundSample(i, 11, 20, 20, 20));
        }

        var filtered = TextMaskAnalyzer.FilterRingOutliers(ring, Color.FromRgb(240, 240, 240), roughness: 0);
        Assert.AreEqual(40, filtered.Count);
    }

    [TestMethod]
    public void SuppressRules_ClearsThinUnderlineButKeepsGlyphs()
    {
        int rw = 24;
        int rh = 12;
        var core = new byte[rw * rh];
        // Vertical glyph stroke in columns 4..6, rows 2..8
        for (int y = 2; y <= 8; y++)
        {
            for (int x = 4; x <= 6; x++)
            {
                core[(y * rw) + x] = 1;
            }
        }

        // Full-width thin underline at row 10
        for (int x = 0; x < rw; x++)
        {
            core[(10 * rw) + x] = 1;
        }

        int initial = core.Count(b => b != 0);
        int remaining = TextMaskAnalyzer.SuppressRules(core, rw, rh, initial);

        Assert.AreEqual(21, remaining);
        Assert.AreEqual(0, core[(10 * rw) + 12], "underline pixel should be cleared");
        Assert.AreEqual(1, core[(5 * rw) + 5], "glyph stroke should remain");
    }

    [TestMethod]
    public void ClassifyWeight_DistinguishesNormalSemiBoldAndBold()
    {
        Assert.AreEqual(TextWeightKind.Normal, TextMaskAnalyzer.ClassifyWeight(30, strokeWidth: 1.5, boxHeight: 24));
        Assert.AreEqual(TextWeightKind.SemiBold, TextMaskAnalyzer.ClassifyWeight(30, strokeWidth: 2.2, boxHeight: 24));
        Assert.AreEqual(TextWeightKind.Bold, TextMaskAnalyzer.ClassifyWeight(30, strokeWidth: 3.1, boxHeight: 24));
    }

    [TestMethod]
    public void DetectOutlineColor_ReturnsOutlineOnNoisyOrLowContrastBackground()
    {
        Assert.IsNull(TextMaskAnalyzer.DetectOutlineColor(
            MaskFillKind.Solid, hasPlate: false, roughness: 0, Colors.Black, Colors.White));

        var noisyWhiteText = TextMaskAnalyzer.DetectOutlineColor(
            MaskFillKind.Inpaint, hasPlate: false, roughness: 12, Colors.White, Color.FromRgb(120, 120, 120));
        Assert.IsNotNull(noisyWhiteText);
        Assert.AreEqual(0, noisyWhiteText.Value.R);

        var lowContrastDark = TextMaskAnalyzer.DetectOutlineColor(
            MaskFillKind.Solid, hasPlate: true, roughness: 0, Color.FromRgb(40, 40, 40), Color.FromRgb(70, 70, 70));
        Assert.IsNotNull(lowContrastDark);
        Assert.AreEqual(255, lowContrastDark.Value.R);
    }

    [TestMethod]
    public void TryBuild_WithCharBoxes_PreservesPixelsOutsideCharBoxes()
    {
        var pixels = Fill(Width, Height, 255, 255, 255);
        // Simulate an inline icon on the left (x=24..34) and text glyph bars on the right (x=50..90)
        FillRect(pixels, 24, 26, 34, 42, 20, 20, 20);
        PaintGlyphBars(pixels, x0: 50, y0: 26, bars: 4, barWidth: 5, barHeight: 16, r: 20, g: 20, b: 20);

        var charBoxes = new[]
        {
            new Rect(50, 26, 5, 16),
            new Rect(59, 26, 5, 16),
            new Rect(68, 26, 5, 16),
            new Rect(77, 26, 5, 16),
        };

        var result = TextMaskAnalyzer.TryBuild(
            pixels,
            Width * 4,
            Width,
            Height,
            new Rect(20, 22, 90, 24),
            charBoxes);

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsUsable);
        Assert.AreEqual(0, MaskAt(result, 29, 34), "inline icon outside CharBoxes must stay untouched");
        Assert.AreEqual(1, MaskAt(result, 52, 34), "glyph inside CharBoxes must be masked");
    }

    private static void PaintGlyphBars(
        byte[] pixels,
        int x0,
        int y0,
        int bars,
        int barWidth,
        int barHeight,
        byte r,
        byte g,
        byte b)
    {
        int stride = Width * 4;
        for (int bar = 0; bar < bars; bar++)
        {
            int left = x0 + (bar * (barWidth + 4));
            for (int y = y0; y < y0 + barHeight; y++)
            {
                for (int x = left; x < left + barWidth; x++)
                {
                    int i = (y * stride) + (x * 4);
                    pixels[i] = b;
                    pixels[i + 1] = g;
                    pixels[i + 2] = r;
                    pixels[i + 3] = 255;
                }
            }
        }
    }
}
