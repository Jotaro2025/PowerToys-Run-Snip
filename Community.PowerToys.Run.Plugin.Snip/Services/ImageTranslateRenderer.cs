// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// WeChat-style image translate rendering. For each OCR region it builds a glyph mask
/// (local background plane / interior median), erases only the glyph pixels (Telea-like
/// inpaint or exact plane fill), then paints the translation in the sampled original
/// color with wrapping + adaptive font size. Axis-aligned lines are grouped into
/// paragraphs so long translations reflow instead of shrinking per line. Quad path uses
/// a pure WPF affine transform — no OpenCV.
/// </summary>
public static partial class ImageTranslateRenderer
{
    private const double MinQuadArea = 8.0;
    private const double MinEdgeLength = 2.0;

    private static readonly Typeface NormalTypeface = new Typeface(
        new FontFamily("Microsoft YaHei UI, Segoe UI, Arial"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private static readonly Typeface SemiBoldTypeface = new Typeface(
        new FontFamily("Microsoft YaHei UI, Segoe UI, Arial"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Typeface BoldTypeface = new Typeface(
        new FontFamily("Microsoft YaHei UI, Segoe UI, Arial"),
        FontStyles.Normal,
        FontWeights.Bold,
        FontStretches.Normal);

    private static bool IsUnchangedTranslation(string source, string translation)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation))
        {
            return false;
        }

        return string.Equals(source.Trim(), translation.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static Typeface SelectTypeface(TextWeightKind weight)
        => weight switch
        {
            TextWeightKind.Bold => BoldTypeface,
            TextWeightKind.SemiBold => SemiBoldTypeface,
            _ => NormalTypeface,
        };

    /// <summary>Outward expansion of the OCR box before erase/paint (pixels).</summary>
    internal const double BoxExpandX = 3;

    /// <summary>Outward expansion of the OCR box before erase/paint (pixels).</summary>
    internal const double BoxExpandY = 2;

    /// <summary>Inner horizontal padding so glyphs are not flush to the fill edge.</summary>
    internal const double TextPaddingX = 4;

    /// <summary>Inner vertical padding so glyphs are not flush to the fill edge.</summary>
    internal const double TextPaddingY = 3;

    /// <summary>Smallest font size used when fitting wrapped text into the box.</summary>
    internal const double MinFontSize = 8;

    /// <summary>Largest font size considered when fitting text.</summary>
    internal const double MaxFontSize = 48;

    /// <summary>
    /// Extra height the erase/paint box may grow by when the translation needs more
    /// lines than the OCR box had, so long translations are not silently dropped.
    /// </summary>
    internal const double MaxBoxGrowth = 40;

    /// <summary>Luminance distance from the sampled background that counts as ink.</summary>
    internal const int InkDelta = 40;

    /// <summary>Luminance distance that counts as a flat tint (inline-code background).</summary>
    internal const int TintDelta = 8;

    /// <summary>Rows a flat tint may add on top of the ink expansion, per side.</summary>
    internal const int TintRowBudget = 2;

    /// <summary>Fraction of the box width tinted before a row counts as a background strip.</summary>
    internal const double MinTintFraction = 0.05;

    /// <summary>Ring distances (pixels outside the box) used for background sampling.</summary>
    internal static readonly int[] SampleRingOffsets = { 1, 2, 3, 5 };

    /// <summary>
    /// Paints translations over <paramref name="source"/> and returns a new frozen bitmap.
    /// </summary>
    public static BitmapSource Render(
        BitmapSource source,
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyList<string> translations,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(translations);
        if (lines.Count != translations.Count)
        {
            throw new ArgumentException("lines and translations must have the same count.");
        }

        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return source;
        }

        // Work in Bgra32 so we can sample / inpaint cheaply.
        var converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var writable = new WriteableBitmap(converted);
        var jobs = new List<DrawJob>(lines.Count);

        // Inpaint directly on BackBuffer (Span) — no full-frame byte[] + double Marshal.Copy.
        // Unlock before DrawingVisual so Lock/Unlock only covers pixel mutation.
        writable.Lock();
        try
        {
            int stride = writable.BackBufferStride;
            int byteCount = checked(stride * height);
            Span<byte> pixels;
            unsafe
            {
                pixels = new Span<byte>((void*)writable.BackBuffer, byteCount);
            }

            // Group visual lines into paragraphs: a long translation reflows over the
            // paragraph's union box instead of being squeezed into one line box.
            var paragraphs = TranslateParagraph.Group(lines);
            foreach (var paragraph in paragraphs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (paragraph.IsSingleLine)
                {
                    RenderSingleLine(
                        pixels,
                        stride,
                        width,
                        height,
                        writable,
                        lines,
                        translations,
                        paragraph.LineIndices[0],
                        jobs,
                        cancellationToken);
                }
                else
                {
                    RenderParagraph(
                        pixels,
                        stride,
                        width,
                        height,
                        writable,
                        lines,
                        translations,
                        paragraph,
                        jobs,
                        cancellationToken);
                }
            }
        }
        finally
        {
            writable.Unlock();
        }

        // Composite glyphs into the same WriteableBitmap via per-region RTBs
        // (no second full-frame RenderTargetBitmap — cuts peak ~1× frame),
        // reusing one rented copy buffer and a single Lock/Unlock pair.
        byte[]? blitBuffer = null;
        writable.Lock();
        try
        {
            foreach (var job in jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (job.Kind)
                {
                    case DrawKind.Quad:
                        BlitQuadText(writable, job, ref blitBuffer);
                        break;
                    case DrawKind.Paragraph:
                        BlitParagraphText(writable, job, ref blitBuffer);
                        break;
                    default:
                        BlitAxisText(writable, job, ref blitBuffer);
                        break;
                }
            }
        }
        finally
        {
            writable.Unlock();
            if (blitBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(blitBuffer);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (writable.CanFreeze)
        {
            writable.Freeze();
        }

        return writable;
    }

    private static void RenderSingleLine(
        Span<byte> pixels,
        int stride,
        int width,
        int height,
        WriteableBitmap dest,
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyList<string> translations,
        int index,
        List<DrawJob> jobs,
        CancellationToken cancellationToken)
    {
        var line = lines[index];
        var text = translations[index];
        if (line == null || string.IsNullOrWhiteSpace(text) || IsUnchangedTranslation(line.Text, text))
        {
            return;
        }

        if (IsRotatedQuad(line.Corners)
            && TryGetUsableQuad(line, width, height, out var quad, out double localW, out double localH))
        {
            if (localW < localH * 0.65 && text.Trim().Length >= 2)
            {
                quad = new[] { quad[3], quad[0], quad[1], quad[2] };
                (localW, localH) = (localH, localW);
            }

            var bounds = Clamp(BoundsOf(quad), width, height);
            if (bounds.Width < 2 || bounds.Height < 2)
            {
                return;
            }

            var eraseBox = ExpandBox(bounds, 1, 1, width, height);
            var style = EraseSmart(pixels, stride, width, height, eraseBox, dest, cancellationToken, line.CharBoxes);
            double cap = FontCap(new Rect(0, 0, localW, localH), style.InkHeight, line.CharBoxes);
            var quadLayout = BuildTextLayout(
                text,
                Math.Max(1, localW - (TextPaddingX * 2)),
                Math.Max(1, localH - (TextPaddingY * 2)),
                cap,
                style.Weight);
            jobs.Add(DrawJob.ForQuad(quad, localW, localH, quadLayout, style.Foreground, style.Weight, style.OutlineColor));
            return;
        }

        var raw = Clamp(line.Box, width, height);
        if (raw.Width < 2 || raw.Height < 2)
        {
            return;
        }

        // Sample the surround before the box grows: the extra rows the translation
        // needs may already hold neighbouring text.
        var bg = SampleBackground(pixels, stride, width, height, raw);
        var paintBox = ExpandBox(raw, BoxExpandX, BoxExpandY, width, height);
        paintBox = ExpandToCoverInk(pixels, stride, width, height, paintBox, bg);
        var textStyle = EraseSmart(pixels, stride, width, height, paintBox, dest, cancellationToken, line.CharBoxes);

        // Font size is capped by the original line height, so growing the box only
        // buys wrapped lines, never an inflated font.
        double contentWidth = Math.Max(1, paintBox.Width - (TextPaddingX * 2));
        double fontCap = FontCap(raw, textStyle.InkHeight, line.CharBoxes);
        var layout = BuildTextLayout(
            text,
            contentWidth,
            Math.Max(1, paintBox.Height - (TextPaddingY * 2)),
            fontCap,
            textStyle.Weight);

        // If the translation needed to shrink or wrap, try expanding into empty
        // matching background on the right before shrinking or growing downward.
        if (layout.FontSize < fontCap * 0.92 || layout.Size.Height + (TextPaddingY * 2) > paintBox.Height + 0.5)
        {
            var wider = TryExpandRightForFit(pixels, stride, width, height, paintBox, bg, lines, index);
            if (wider.Width > paintBox.Width + 0.5)
            {
                double widerContent = Math.Max(1, wider.Width - (TextPaddingX * 2));
                var widerLayout = BuildTextLayout(
                    text,
                    widerContent,
                    Math.Max(1, wider.Height - (TextPaddingY * 2)),
                    fontCap,
                    textStyle.Weight);
                if (widerLayout.FontSize > layout.FontSize + 0.5)
                {
                    paintBox = wider;
                    contentWidth = widerContent;
                    layout = widerLayout;
                }
            }
        }

        double maxBottom = AvailableBottomForBox(lines, paintBox, index, height);
        var grown = GrowBoxToFit(paintBox, layout.Size.Height + (TextPaddingY * 2), width, height, maxBottom);
        if (grown.Height > paintBox.Height + 0.5)
        {
            // Re-fit after growth: the extra height may allow a larger (but still
            // capped) font, and the layout must match the box we actually draw into.
            paintBox = grown;
            layout = BuildTextLayout(
                text,
                contentWidth,
                Math.Max(1, paintBox.Height - (TextPaddingY * 2)),
                fontCap,
                textStyle.Weight);
        }

        jobs.Add(DrawJob.ForAxis(paintBox, raw, layout, textStyle.Foreground, textStyle.Weight, textStyle.OutlineColor));
    }

    /// <summary>
    /// Font-size ceiling for one source line. The OCR box includes leading/padding, so
    /// its height overestimates the original font; the glyph-mask height
    /// (ascender→descender) tracks the real size much more closely. The box cap still
    /// bounds the result, and lines without a usable mask keep the old box-based cap.
    /// </summary>
    private static double FontCap(Rect raw, double inkHeight, IReadOnlyList<Rect>? charBoxes = null)
    {
        double boxCap = Math.Max(MinFontSize + 0.5, raw.Height - 2.0);
        double cap = boxCap;
        if (inkHeight > 1)
        {
            double inkCap = Math.Max(MinFontSize + 0.5, inkHeight * 1.05);
            cap = Math.Min(cap, inkCap);
        }

        if (charBoxes != null && charBoxes.Count > 0)
        {
            var heights = new double[charBoxes.Count];
            for (int i = 0; i < charBoxes.Count; i++)
            {
                heights[i] = charBoxes[i].Height;
            }

            Array.Sort(heights);

            // Use the 90th percentile so lowercase x-height glyphs do not pull the cap down.
            int idx = Math.Min(heights.Length - 1, (int)Math.Floor(heights.Length * 0.90));
            double capH = heights[idx];
            if (capH > 2)
            {
                cap = Math.Min(cap, Math.Max(MinFontSize + 0.5, capH * 1.12));
            }
        }

        return cap;
    }

    private static void RenderParagraph(
        Span<byte> pixels,
        int stride,
        int width,
        int height,
        WriteableBitmap dest,
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyList<string> translations,
        TranslateParagraph paragraph,
        List<DrawJob> jobs,
        CancellationToken cancellationToken)
    {
        TextStyle style = default;
        bool hasStyle = false;
        var entries = new List<ParagraphLine>(paragraph.LineIndices.Count);

        foreach (int index in paragraph.LineIndices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = translations[index];
            if (string.IsNullOrWhiteSpace(text))
            {
                // Do not erase a source line that has no replacement to paint.
                continue;
            }

            var raw = Clamp(lines[index].Box, width, height);
            if (raw.Width < 2 || raw.Height < 2)
            {
                continue;
            }

            var bg = SampleBackground(pixels, stride, width, height, raw);
            var paintBox = ExpandToCoverInk(
                pixels,
                stride,
                width,
                height,
                ExpandBox(raw, BoxExpandX, BoxExpandY, width, height),
                bg);

            var lineStyle = EraseSmart(pixels, stride, width, height, paintBox, dest, cancellationToken, lines[index].CharBoxes);
            if (!hasStyle || lineStyle.InkPixels > style.InkPixels)
            {
                style = lineStyle;
                hasStyle = true;
            }

            entries.Add(new ParagraphLine(raw, paintBox, lineStyle, text));
        }

        if (!hasStyle || entries.Count == 0)
        {
            return;
        }

        // Separate UI rows can sit close enough to look like one paragraph. When every
        // translation still fits its own line box at a readable size AND the lines do not
        // look like a wrapped prose paragraph, keep the original line structure; otherwise
        // reflow as one unified block.
        if (!LooksLikeWrappedProse(entries, paragraph.Box.Width)
            && TryRenderPerLine(entries, width, height, jobs))
        {
            return;
        }

        string joined = JoinTranslationParts(entries.Select(e => e.Text).ToList());
        double top = paragraph.Box.Top;
        double maxHeight = AvailableHeight(lines, paragraph, height);

        double contentWidth = Math.Max(1, paragraph.Box.Width - (TextPaddingX * 2));
        double fontCap = FontCap(entries[0].Raw, entries[0].Style.InkHeight);
        for (int i = 1; i < entries.Count; i++)
        {
            fontCap = Math.Max(fontCap, FontCap(entries[i].Raw, entries[i].Style.InkHeight));
        }

        fontCap = Math.Min(fontCap, Math.Max(MinFontSize + 0.5, paragraph.LineHeight - 2.0));

        var layout = BuildTextLayout(
            joined,
            contentWidth,
            Math.Max(1, maxHeight - (TextPaddingY * 2)),
            fontCap,
            style.Weight);

        double blockHeight = Math.Min(
            Math.Max(1, maxHeight),
            Math.Max(paragraph.Box.Height, layout.Size.Height + (TextPaddingY * 2)));
        var block = new Rect(paragraph.Box.X, top, paragraph.Box.Width, blockHeight);

        var first = Clamp(lines[paragraph.LineIndices[0]].Box, width, height);
        var alignment = paragraph.Alignment switch
        {
            ParagraphAlignment.Center => TextAlignment.Center,
            ParagraphAlignment.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };

        jobs.Add(DrawJob.ForParagraph(block, first, layout, style.Foreground, style.Weight, alignment, style.OutlineColor));
    }

    /// <summary>
    /// Paints each paragraph line into its own box when the translation fits at no less
    /// than 80% of the line's natural font size. Returns false when any line needs more
    /// room, in which case the caller reflows the whole paragraph as one block.
    /// </summary>
    private static bool TryRenderPerLine(
        List<ParagraphLine> entries,
        int width,
        int height,
        List<DrawJob> jobs)
    {
        var layouts = new TextLayout[entries.Count];
        var boxes = new Rect[entries.Count];

        // One cap for the whole paragraph: OCR box heights vary by a few pixels with
        // ascenders/descenders, and per-line caps would paint neighbouring rows at
        // visibly different sizes. The smallest cap wins so every line still fits.
        double sharedCap = FontCap(entries[0].Raw, entries[0].Style.InkHeight);
        for (int i = 1; i < entries.Count; i++)
        {
            sharedCap = Math.Min(sharedCap, FontCap(entries[i].Raw, entries[i].Style.InkHeight));
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var layout = BuildTextLayout(
                entry.Text,
                Math.Max(1, entry.PaintBox.Width - (TextPaddingX * 2)),
                Math.Max(1, entry.PaintBox.Height - (TextPaddingY * 2)),
                sharedCap,
                entry.Style.Weight);

            if (layout.FontSize < Math.Max(MinFontSize + 0.5, sharedCap * 0.8))
            {
                return false;
            }

            layouts[i] = layout;
            boxes[i] = entry.PaintBox;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var layout = layouts[i];
            double maxBottom = (i + 1) < entries.Count
                ? Math.Max(boxes[i].Bottom, entries[i + 1].PaintBox.Top - 1)
                : height;
            var grown = GrowBoxToFit(boxes[i], layout.Size.Height + (TextPaddingY * 2), width, height, maxBottom);
            if (grown.Height > boxes[i].Height + 0.5)
            {
                boxes[i] = grown;
                layout = BuildTextLayout(
                    entry.Text,
                    Math.Max(1, grown.Width - (TextPaddingX * 2)),
                    Math.Max(1, grown.Height - (TextPaddingY * 2)),
                    sharedCap,
                    entry.Style.Weight);
            }

            jobs.Add(DrawJob.ForAxis(boxes[i], entry.Raw, layout, entry.Style.Foreground, entry.Style.Weight, entry.Style.OutlineColor));
        }

        return true;
    }

    /// <summary>
    /// True when consecutive lines form a wrapped prose paragraph (at least one non-final
    /// line spans most of the paragraph width) rather than short independent UI rows.
    /// </summary>
    private static bool LooksLikeWrappedProse(List<ParagraphLine> entries, double paragraphWidth)
    {
        if (entries.Count < 2 || paragraphWidth <= 0)
        {
            return false;
        }

        if (entries.Count >= 3)
        {
            return true;
        }

        double leftTolerance = Math.Max(20, entries[0].Raw.Height * 1.5);
        return Math.Abs(entries[0].Raw.Left - entries[1].Raw.Left) <= leftTolerance
            && entries[0].Raw.Width >= paragraphWidth * 0.72
            && entries[1].Raw.Width < paragraphWidth * 0.90;
    }

    /// <summary>
    /// Vertical room a paragraph may use: down to the next (non-member) line, capped so
    /// one paragraph cannot paint over a large unrelated area.
    /// </summary>
    private static double AvailableHeight(
        IReadOnlyList<OcrTextLine> lines,
        TranslateParagraph paragraph,
        int imageHeight)
    {
        double nextTop = imageHeight;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i] == null || paragraph.LineIndices.Contains(i))
            {
                continue;
            }

            var other = lines[i].Box;
            double horizOverlap = Math.Min(paragraph.Box.Right, other.Right) - Math.Max(paragraph.Box.Left, other.Left);
            if (horizOverlap <= 0)
            {
                continue;
            }

            double top = other.Top;
            if (top > paragraph.Box.Top + 1 && top < nextTop)
            {
                nextTop = top;
            }
        }

        double capBottom = Math.Min(
            nextTop - 2,
            paragraph.Box.Top + (paragraph.Box.Height * 2.5) + 60);
        return Math.Max(paragraph.Box.Height, capBottom - paragraph.Box.Top);
    }

    /// <summary>
    /// Joins per-line translations into one paragraph. A space is inserted only when the
    /// boundary is not CJK↔CJK, so Chinese output stays tight and Latin stays readable.
    /// </summary>
    internal static string JoinTranslationParts(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var builder = new StringBuilder();
        foreach (string part in parts)
        {
            string? trimmed = part?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (builder.Length > 0 && NeedsSpace(builder[^1], trimmed[0]))
            {
                builder.Append(' ');
            }

            builder.Append(trimmed);
        }

        return builder.ToString();
    }

    private static bool NeedsSpace(char left, char right)
        => !(IsCjk(left) && IsCjk(right));

    private static bool IsCjk(char value)
        => (value >= 0x2E80 && value <= 0x9FFF)
        || (value >= 0xF900 && value <= 0xFAFF)
        || (value >= 0xFF00 && value <= 0xFFEF)
        || (value >= 0x3000 && value <= 0x303F);

    /// <summary>
    /// Erases one region and returns the style to paint with. Preferred path: analyze a
    /// glyph mask and erase only those pixels (exact plane fill / flat fill / inpaint).
    /// Fallback (no plausible mask): erase the whole box with a plane or Telea fill.
    /// </summary>
    private static TextStyle EraseSmart(
        Span<byte> pixels,
        int stride,
        int width,
        int height,
        Rect box,
        WriteableBitmap dest,
        CancellationToken cancellationToken,
        IReadOnlyList<Rect>? charBoxes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mask = TextMaskAnalyzer.TryBuild(pixels, stride, width, height, box, charBoxes);
        if (mask != null && mask.IsUsable && mask.MaskPixelCount > 0)
        {
            bool filled = mask.FillKind switch
            {
                MaskFillKind.Plane => mask.FillWithPlane(pixels, stride, width, height),
                MaskFillKind.Solid => FillMaskSolid(mask, pixels, stride, width, height),
                _ => LightInpaint.TryInpaintMask(
                    pixels,
                    stride,
                    width,
                    height,
                    mask.Mask,
                    mask.Width,
                    mask.Left,
                    mask.Top,
                    mask.Left + mask.Width,
                    mask.Top + mask.Height,
                    mask.InpaintRadius,
                    cancellationToken),
            };

            if (!filled)
            {
                mask.FillSolid(pixels, stride, width, height);
            }

            AddDirtyRegion(dest, mask.Bounds, width, height);
            return new TextStyle(
                mask.Foreground,
                mask.Weight,
                mask.OutlineColor,
                mask.MaskPixelCount,
                Math.Max(0, mask.Bounds.Height - 2));
        }

        // No reliable glyph mask (photo background, very low contrast, tiny box).
        var bg = SampleBackground(pixels, stride, width, height, box);
        var ring = new List<BackgroundSample>(160);
        CollectRingSamples(pixels, stride, width, height, box, ring);
        var filteredRing = TextMaskAnalyzer.FilterRingOutliers(ring, bg, roughness: 8);
        var plane = BackgroundPlane.Fit(filteredRing);
        if (plane != null)
        {
            plane.FillRect(
                pixels,
                stride,
                width,
                height,
                (int)Math.Floor(box.X),
                (int)Math.Floor(box.Y),
                (int)Math.Ceiling(box.Right),
                (int)Math.Ceiling(box.Bottom));
        }
        else
        {
            EraseRegion(pixels, stride, width, height, box, bg, cancellationToken);
        }

        AddDirtyRegion(dest, box, width, height);
        Color foreground = mask is { IsUsable: true } ? mask.Foreground : ContrastingText(bg);
        Color? outline = mask is { IsUsable: true }
            ? mask.OutlineColor
            : TextMaskAnalyzer.DetectOutlineColor(MaskFillKind.Inpaint, hasPlate: false, roughness: 16, foreground, bg);
        return new TextStyle(foreground, TextWeightKind.Normal, outline, inkPixels: 0, inkHeight: 0);
    }

    private static bool FillMaskSolid(
        TextMaskResult mask,
        Span<byte> pixels,
        int stride,
        int width,
        int height)
    {
        mask.FillSolid(pixels, stride, width, height);
        return true;
    }

    /// <summary>
    /// Measures and wraps the translation once, up front: every draw call must use
    /// the same numbers, otherwise a size that merely "fits" by measurement can be
    /// clipped away entirely at draw time.
    /// </summary>
    private static TextLayout BuildTextLayout(
        string text,
        double maxWidth,
        double maxHeight,
        double maxFontSize,
        TextWeightKind weight)
    {
        var cache = new TextMeasureCache(weight);
        double fontSize = FitFontSize(text, maxWidth, maxHeight, maxFontSize, cache);
        string display = WrapTextCore(text, maxWidth, fontSize, cache);
        var size = MeasureUnclipped(display, fontSize, maxWidth, weight);
        return new TextLayout(display, fontSize, size);
    }

    /// <summary>
    /// Vertical bottom limit for a single line box so downward growth never overwrites
    /// another OCR line sitting below it.
    /// </summary>
    internal static double AvailableBottomForBox(
        IReadOnlyList<OcrTextLine> lines,
        Rect box,
        int excludeIndex,
        int imageHeight)
    {
        double limit = imageHeight;
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == excludeIndex || lines[i] == null)
            {
                continue;
            }

            var other = lines[i].Box;
            if (other.Top < box.Top + 1)
            {
                continue;
            }

            double horizOverlap = Math.Min(box.Right, other.Right) - Math.Max(box.Left, other.Left);
            if (horizOverlap > 0)
            {
                limit = Math.Min(limit, Math.Max(box.Bottom, other.Top - 2));
            }
        }

        return limit;
    }

    /// <summary>
    /// Expands <paramref name="paintBox"/> slightly to the right into empty matching
    /// background when no neighbouring line occupies that space, avoiding abrupt font
    /// shrinkage on single-line translations that are just slightly wider than the source.
    /// </summary>
    internal static Rect TryExpandRightForFit(
        ReadOnlySpan<byte> pixels,
        int stride,
        int width,
        int height,
        Rect paintBox,
        Color bg,
        IReadOnlyList<OcrTextLine> lines,
        int excludeIndex)
    {
        double maxExtra = Math.Clamp(paintBox.Width * 0.35, 16, 64);
        double maxRight = Math.Min(width, paintBox.Right + maxExtra);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == excludeIndex || lines[i] == null)
            {
                continue;
            }

            var other = lines[i].Box;
            double vertOverlap = Math.Min(paintBox.Bottom, other.Bottom) - Math.Max(paintBox.Top, other.Top);
            if (vertOverlap > 0 && other.Left >= paintBox.Right - 2)
            {
                maxRight = Math.Min(maxRight, other.Left - 4);
            }
        }

        int startX = (int)Math.Ceiling(paintBox.Right);
        int endX = (int)Math.Floor(maxRight);
        if (endX <= startX + 4)
        {
            return paintBox;
        }

        int y0 = Math.Clamp((int)Math.Floor(paintBox.Top) + 2, 0, height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(paintBox.Bottom) - 2, y0 + 1, height);
        int safeRight = startX;
        for (int x = startX; x < endX; x++)
        {
            bool columnClean = true;
            for (int y = y0; y < y1; y += 2)
            {
                int i = (y * stride) + (x * 4);
                int delta = Math.Max(
                    Math.Abs(pixels[i] - bg.B),
                    Math.Max(Math.Abs(pixels[i + 1] - bg.G), Math.Abs(pixels[i + 2] - bg.R)));
                if (delta > 20)
                {
                    columnClean = false;
                    break;
                }
            }

            if (!columnClean)
            {
                break;
            }

            safeRight = x + 1;
        }

        return safeRight > startX + 4
            ? new Rect(paintBox.X, paintBox.Y, safeRight - paintBox.X, paintBox.Height)
            : paintBox;
    }

    internal static Rect GrowBoxToFit(Rect paintBox, double neededHeight, int width, int height)
        => GrowBoxToFit(paintBox, neededHeight, width, height, height);

    /// <summary>
    /// Grows <paramref name="paintBox"/> vertically (down first, then up, clamped to
    /// <paramref name="maxBottom"/> and the image) when the laid-out translation is
    /// taller than the OCR box, so long translations keep their tail instead of being
    /// cut after the first line. Growth is capped so a short OCR line cannot erase an
    /// unbounded page area.
    /// </summary>
    internal static Rect GrowBoxToFit(Rect paintBox, double neededHeight, int width, int height, double maxBottom)
    {
        if (height <= 0 || neededHeight <= paintBox.Height + 0.5)
        {
            return paintBox;
        }

        double effectiveBottom = Math.Clamp(maxBottom, paintBox.Bottom, height);
        double cap = Math.Min(height, Math.Max(paintBox.Height * 2, paintBox.Height + MaxBoxGrowth));
        double target = Math.Min(neededHeight, cap);
        double y = paintBox.Y;
        if (y + target > effectiveBottom)
        {
            y = Math.Max(0, effectiveBottom - target);
            target = Math.Min(target, effectiveBottom - y);
        }

        return Clamp(new Rect(paintBox.X, y, paintBox.Width, target), width, height);
    }

    /// <summary>
    /// Grows a paint box vertically while the rows just outside it still hold ink.
    /// OCR boxes hug the x-height, so ascenders/descenders of the very line being
    /// translated poke out of the fixed expansion. The mask then samples those border
    /// strokes and drags their color inward (grey smudges), while the uncovered tips
    /// survive as stray "black dots". Growth is capped at a fraction of the box height
    /// so a tight line pitch cannot swallow the neighbouring line.
    /// </summary>
    internal static Rect ExpandToCoverInk(ReadOnlySpan<byte> pixels, int stride, int width, int height, Rect box, Color background)
    {
        if (box.Height <= 0 || box.Width <= 0 || width <= 0 || height <= 0)
        {
            return box;
        }

        int x0 = Math.Clamp((int)Math.Floor(box.X), 0, width - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(box.Right), x0 + 1, width);
        int bgLuma = (background.R + background.G + background.B) / 3;
        int maxExtra = Math.Max(2, Math.Min(6, (int)Math.Ceiling(box.Height * 0.4)));

        int top = (int)Math.Floor(box.Y);
        for (int extra = 1; extra <= maxExtra; extra++)
        {
            int row = top - 1;
            if (row < 0 || !RowHasInk(pixels, stride, x0, x1, row, bgLuma))
            {
                break;
            }

            top = row;
        }

        int bottom = (int)Math.Ceiling(box.Bottom);
        for (int extra = 1; extra <= maxExtra; extra++)
        {
            int row = bottom;
            if (row >= height || !RowHasInk(pixels, stride, x0, x1, row, bgLuma))
            {
                break;
            }

            bottom = row + 1;
        }

        // Inline-code backgrounds extend past the glyph box as flat light-grey strips;
        // covering a couple more rows keeps those from surviving as faint smears.
        for (int extra = 1; extra <= TintRowBudget; extra++)
        {
            int row = top - 1;
            if (row < 0 || !RowHasTint(pixels, stride, x0, x1, row, bgLuma))
            {
                break;
            }

            top = row;
        }

        for (int extra = 1; extra <= TintRowBudget; extra++)
        {
            int row = bottom;
            if (row >= height || !RowHasTint(pixels, stride, x0, x1, row, bgLuma))
            {
                break;
            }

            bottom = row + 1;
        }

        return Clamp(new Rect(box.X, top, box.Width, bottom - top), width, height);
    }

    private static bool RowHasInk(ReadOnlySpan<byte> pixels, int stride, int x0, int x1, int y, int backgroundLuma)
    {
        int offset = y * stride;
        for (int x = x0; x < x1; x++)
        {
            int i = offset + (x * 4);
            int luma = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
            if (Math.Abs(luma - backgroundLuma) > InkDelta)
            {
                return true;
            }
        }

        return false;
    }

    private static bool RowHasTint(ReadOnlySpan<byte> pixels, int stride, int x0, int x1, int y, int backgroundLuma)
    {
        int offset = y * stride;
        int tinted = 0;
        for (int x = x0; x < x1; x++)
        {
            int i = offset + (x * 4);
            int luma = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
            if (Math.Abs(luma - backgroundLuma) > TintDelta)
            {
                tinted++;
            }
        }

        return tinted * 100 >= (x1 - x0) * (int)(MinTintFraction * 100);
    }

    private static void BlitAxisText(WriteableBitmap dest, DrawJob job, ref byte[]? blitBuffer)
    {
        var region = ComputeBlitRegion(job.Box, dest.PixelWidth, dest.PixelHeight);
        if (region.IsEmpty)
        {
            return;
        }

        // Draw in region-local space so a box clipped at the image edge keeps its layout.
        var localBox = new Rect(job.Box.X - region.X, job.Box.Y - region.Y, job.Box.Width, job.Box.Height);
        var localAnchor = new Rect(job.Anchor.X - region.X, job.Anchor.Y - region.Y, job.Anchor.Width, job.Anchor.Height);
        var dv = new DrawingVisual();
        TextOptions.SetTextFormattingMode(dv, TextFormattingMode.Display);
        using (var dc = dv.RenderOpen())
        {
            DrawAxisText(dc, localBox, localAnchor, job.Layout, job.Foreground, job.Weight, job.OutlineColor);
        }

        var rtb = new RenderTargetBitmap(region.Width, region.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        AlphaBlendIntoLocked(dest, rtb, region.X, region.Y, ref blitBuffer);
    }

    private static void BlitParagraphText(WriteableBitmap dest, DrawJob job, ref byte[]? blitBuffer)
    {
        var region = ComputeBlitRegion(job.Box, dest.PixelWidth, dest.PixelHeight);
        if (region.IsEmpty)
        {
            return;
        }

        var localBox = new Rect(job.Box.X - region.X, job.Box.Y - region.Y, job.Box.Width, job.Box.Height);
        var localAnchor = new Rect(job.Anchor.X - region.X, job.Anchor.Y - region.Y, job.Anchor.Width, job.Anchor.Height);
        var dv = new DrawingVisual();
        TextOptions.SetTextFormattingMode(dv, TextFormattingMode.Display);
        using (var dc = dv.RenderOpen())
        {
            DrawParagraphText(dc, localBox, localAnchor, job.Layout, job.Foreground, job.Weight, job.Alignment, job.OutlineColor);
        }

        var rtb = new RenderTargetBitmap(region.Width, region.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        AlphaBlendIntoLocked(dest, rtb, region.X, region.Y, ref blitBuffer);
    }

    private static void BlitQuadText(WriteableBitmap dest, DrawJob job, ref byte[]? blitBuffer)
    {
        if (job.Quad == null)
        {
            return;
        }

        var region = ComputeBlitRegion(BoundsOf(job.Quad), dest.PixelWidth, dest.PixelHeight);
        if (region.IsEmpty)
        {
            return;
        }

        // Draw in region-local space: translate quad so region top-left is (0,0).
        var localQuad = OffsetQuad(job.Quad, -region.X, -region.Y);

        var dv = new DrawingVisual();
        TextOptions.SetTextFormattingMode(dv, TextFormattingMode.Display);
        using (var dc = dv.RenderOpen())
        {
            DrawQuadText(dc, localQuad, job.LocalWidth, job.LocalHeight, job.Layout, job.Foreground, job.Weight, job.OutlineColor);
        }

        var rtb = new RenderTargetBitmap(region.Width, region.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        AlphaBlendIntoLocked(dest, rtb, region.X, region.Y, ref blitBuffer);
    }

    /// <summary>
    /// Integer pixel region covering <paramref name="bounds"/>, clipped to the image
    /// (floor left/top, ceil right/bottom). Empty when nothing is inside the image.
    /// </summary>
    internal static Int32Rect ComputeBlitRegion(Rect bounds, int imageWidth, int imageHeight)
    {
        if (bounds.IsEmpty || imageWidth <= 0 || imageHeight <= 0
            || double.IsNaN(bounds.X) || double.IsNaN(bounds.Y)
            || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height))
        {
            return Int32Rect.Empty;
        }

        int left = (int)Math.Floor(Math.Max(0, bounds.X));
        int top = (int)Math.Floor(Math.Max(0, bounds.Y));
        int right = (int)Math.Ceiling(Math.Min(imageWidth, bounds.Right));
        int bottom = (int)Math.Ceiling(Math.Min(imageHeight, bounds.Bottom));
        if (right <= left || bottom <= top)
        {
            return Int32Rect.Empty;
        }

        return new Int32Rect(left, top, right - left, bottom - top);
    }

    internal static Point[] OffsetQuad(IReadOnlyList<Point> quad, double dx, double dy)
    {
        ArgumentNullException.ThrowIfNull(quad);
        var result = new Point[quad.Count];
        for (int i = 0; i < quad.Count; i++)
        {
            result[i] = new Point(quad[i].X + dx, quad[i].Y + dy);
        }

        return result;
    }

    /// <summary>Pbgra32 overlay → already-locked Bgra32 dest via <see cref="BlendPremultipliedOver"/>.</summary>
    private static void AlphaBlendIntoLocked(
        WriteableBitmap dest,
        RenderTargetBitmap src,
        int destX,
        int destY,
        ref byte[]? blitBuffer)
    {
        int sw = src.PixelWidth;
        int sh = src.PixelHeight;
        int srcStride = sw * 4;
        int byteCount = checked(srcStride * sh);
        if (blitBuffer == null || blitBuffer.Length < byteCount)
        {
            if (blitBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(blitBuffer);
            }

            blitBuffer = ArrayPool<byte>.Shared.Rent(byteCount);
        }

        src.CopyPixels(blitBuffer, srcStride, 0);

        int dstStride = dest.BackBufferStride;
        int dw = dest.PixelWidth;
        int dh = dest.PixelHeight;
        Span<byte> dst;
        unsafe
        {
            dst = new Span<byte>((void*)dest.BackBuffer, checked(dstStride * dh));
        }

        var dirty = BlendPremultipliedOver(
            blitBuffer.AsSpan(0, byteCount), srcStride, sw, sh, dst, dstStride, dw, dh, destX, destY);
        if (!dirty.IsEmpty)
        {
            dest.AddDirtyRect(dirty);
        }
    }

    /// <summary>
    /// Source-over blend of a premultiplied BGRA overlay onto an opaque BGRA buffer:
    /// <c>dst = src + dst * (255 - a) / 255</c>, alpha forced to 255. Pixels falling
    /// outside the destination are clipped. Returns the touched destination rect.
    /// </summary>
    internal static Int32Rect BlendPremultipliedOver(
        ReadOnlySpan<byte> src,
        int srcStride,
        int srcWidth,
        int srcHeight,
        Span<byte> dst,
        int dstStride,
        int dstWidth,
        int dstHeight,
        int destX,
        int destY)
    {
        int x0 = Math.Max(0, destX);
        int y0 = Math.Max(0, destY);
        int x1 = Math.Min(dstWidth, destX + srcWidth);
        int y1 = Math.Min(dstHeight, destY + srcHeight);
        if (x1 <= x0 || y1 <= y0)
        {
            return Int32Rect.Empty;
        }

        for (int dy = y0; dy < y1; dy++)
        {
            var srcRow = src.Slice(((dy - destY) * srcStride) + ((x0 - destX) * 4), (x1 - x0) * 4);
            var dstRow = dst.Slice((dy * dstStride) + (x0 * 4), (x1 - x0) * 4);
            for (int o = 0; o < srcRow.Length; o += 4)
            {
                byte sa = srcRow[o + 3];
                if (sa == 0)
                {
                    continue;
                }

                if (sa == 255)
                {
                    dstRow[o] = srcRow[o];
                    dstRow[o + 1] = srcRow[o + 1];
                    dstRow[o + 2] = srcRow[o + 2];
                    dstRow[o + 3] = 255;
                    continue;
                }

                int inv = 255 - sa;
                dstRow[o] = (byte)(((srcRow[o] * 255) + (dstRow[o] * inv)) / 255);
                dstRow[o + 1] = (byte)(((srcRow[o + 1] * 255) + (dstRow[o + 1] * inv)) / 255);
                dstRow[o + 2] = (byte)(((srcRow[o + 2] * 255) + (dstRow[o + 2] * inv)) / 255);
                dstRow[o + 3] = 255;
            }
        }

        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Telea-like inpaint into <paramref name="pixels"/> (typically a BackBuffer
    /// <see cref="Span{T}"/>); falls back to solid median fill for tiny boxes or
    /// when propagation fails.
    /// </summary>
    internal static bool EraseRegion(
        Span<byte> pixels,
        int stride,
        int width,
        int height,
        Rect region,
        Color medianFallback,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int x0 = (int)Math.Floor(region.X);
        int y0 = (int)Math.Floor(region.Y);
        int x1 = (int)Math.Ceiling(region.Right);
        int y1 = (int)Math.Ceiling(region.Bottom);
        x0 = Math.Clamp(x0, 0, width);
        y0 = Math.Clamp(y0, 0, height);
        x1 = Math.Clamp(x1, 0, width);
        y1 = Math.Clamp(y1, 0, height);

        if (LightInpaint.TryInpaintRect(pixels, stride, width, height, x0, y0, x1, y1, cancellationToken: cancellationToken))
        {
            return true;
        }

        LightInpaint.FillRectSolid(
            pixels,
            stride,
            width,
            height,
            x0,
            y0,
            x1,
            y1,
            medianFallback.B,
            medianFallback.G,
            medianFallback.R);
        return false;
    }

    /// <summary>Marks only the erased box dirty (not the full bitmap).</summary>
    private static void AddDirtyRegion(WriteableBitmap bitmap, Rect region, int width, int height)
    {
        int x0 = Math.Clamp((int)Math.Floor(region.X), 0, width);
        int y0 = Math.Clamp((int)Math.Floor(region.Y), 0, height);
        int x1 = Math.Clamp((int)Math.Ceiling(region.Right), 0, width);
        int y1 = Math.Clamp((int)Math.Ceiling(region.Bottom), 0, height);
        if (x1 > x0 && y1 > y0)
        {
            bitmap.AddDirtyRect(new Int32Rect(x0, y0, x1 - x0, y1 - y0));
        }
    }

    private static void AddDirtyRegion(WriteableBitmap bitmap, Int32Rect region, int width, int height)
        => AddDirtyRegion(bitmap, new Rect(region.X, region.Y, region.Width, region.Height), width, height);

    private static void DrawAxisText(
        DrawingContext dc,
        Rect paintBox,
        Rect anchor,
        TextLayout layout,
        Color fg,
        TextWeightKind weight,
        Color? outlineColor)
    {
        double contentWidth = Math.Max(1, paintBox.Width - (TextPaddingX * 2));
        var ft = CreateLaidOutText(layout.Display, layout.FontSize, contentWidth, fg, weight);
        double y = BaselineTop(paintBox, anchor, layout, ft);
        DrawFormattedWithOptionalOutline(dc, ft, new Point(paintBox.X + TextPaddingX, y), layout.FontSize, outlineColor);
    }

    private static void DrawParagraphText(
        DrawingContext dc,
        Rect block,
        Rect anchor,
        TextLayout layout,
        Color fg,
        TextWeightKind weight,
        TextAlignment alignment,
        Color? outlineColor)
    {
        double contentWidth = Math.Max(1, block.Width - (TextPaddingX * 2));
        var ft = CreateLaidOutText(layout.Display, layout.FontSize, contentWidth, fg, weight);
        ft.TextAlignment = alignment;
        double y = BaselineTop(block, anchor, layout, ft);
        DrawFormattedWithOptionalOutline(dc, ft, new Point(block.X + TextPaddingX, y), layout.FontSize, outlineColor);
    }

    private static void DrawFormattedWithOptionalOutline(
        DrawingContext dc,
        FormattedText ft,
        Point origin,
        double fontSize,
        Color? outlineColor)
    {
        if (outlineColor is { } oc)
        {
            var geo = ft.BuildGeometry(origin);
            var pen = new Pen(CreateFrozenBrush(oc), Math.Clamp(fontSize * 0.06, 0.8, 1.5))
            {
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        dc.DrawText(ft, origin);
    }

    /// <summary>
    /// Places the first text baseline on the original line's baseline (box bottom minus
    /// an estimated descent), clamped so the block stays inside the paint box. When the
    /// block is taller than the box (grown for a long translation) it starts at the top.
    /// </summary>
    private static double BaselineTop(Rect paintBox, Rect anchor, TextLayout layout, FormattedText ft)
    {
        double descent = Math.Min(Math.Max(0, anchor.Height) * 0.18, layout.FontSize * 0.22);
        double y = anchor.Bottom - descent - ft.Baseline;
        double minY = paintBox.Y + TextPaddingY;
        if (y < minY)
        {
            y = minY;
        }

        double maxY = paintBox.Bottom - TextPaddingY - ft.Height;
        if (maxY >= minY && y > maxY)
        {
            y = maxY;
        }

        return y;
    }

    private static void DrawQuadText(
        DrawingContext dc,
        Point[] quad,
        double localW,
        double localH,
        TextLayout layout,
        Color fg,
        TextWeightKind weight,
        Color? outlineColor)
    {
        var matrix = CreateAffineFromQuad(quad, localW, localH);
        dc.PushTransform(new MatrixTransform(matrix));
        try
        {
            double contentWidth = Math.Max(1, localW - (TextPaddingX * 2));
            var ft = CreateLaidOutText(layout.Display, layout.FontSize, contentWidth, fg, weight);

            double descent = Math.Min(localH * 0.18, layout.FontSize * 0.22);
            double y = localH - TextPaddingY - descent - ft.Baseline;
            double minY = TextPaddingY;
            if (y < minY)
            {
                y = minY;
            }

            DrawFormattedWithOptionalOutline(dc, ft, new Point(TextPaddingX, y), layout.FontSize, outlineColor);
        }
        finally
        {
            dc.Pop();
        }
    }

    private readonly struct TextStyle
    {
        public TextStyle(
            Color foreground,
            TextWeightKind weight,
            Color? outlineColor,
            int inkPixels,
            double inkHeight)
        {
            Foreground = foreground;
            Weight = weight;
            OutlineColor = outlineColor;
            InkPixels = inkPixels;
            InkHeight = inkHeight;
        }

        public Color Foreground { get; }

        public TextWeightKind Weight { get; }

        public Color? OutlineColor { get; }

        /// <summary>Mask pixels erased for this line; the paragraph keeps the busiest style.</summary>
        public int InkPixels { get; }

        /// <summary>Height of the detected glyph ink (0 when no mask was usable).</summary>
        public double InkHeight { get; }
    }

    private readonly struct ParagraphLine
    {
        public ParagraphLine(Rect raw, Rect paintBox, TextStyle style, string text)
        {
            Raw = raw;
            PaintBox = paintBox;
            Style = style;
            Text = text;
        }

        /// <summary>Original OCR box (baseline anchor).</summary>
        public Rect Raw { get; }

        /// <summary>Expanded erase/paint box.</summary>
        public Rect PaintBox { get; }

        public TextStyle Style { get; }

        public string Text { get; }
    }

    private readonly struct TextLayout
    {
        public TextLayout(string display, double fontSize, Size size)
        {
            Display = display;
            FontSize = fontSize;
            Size = size;
        }

        /// <summary>Already wrapped text (no further layout decisions at draw time).</summary>
        public string Display { get; }

        public double FontSize { get; }

        /// <summary>Unclipped laid-out size of <see cref="Display"/> at <see cref="FontSize"/>.</summary>
        public Size Size { get; }
    }

    private enum DrawKind
    {
        Axis,
        Quad,
        Paragraph,
    }

    private sealed class DrawJob
    {
        private DrawJob()
        {
        }

        public DrawKind Kind { get; private init; }

        /// <summary>Paint/paragraph box in image coordinates.</summary>
        public Rect Box { get; private init; }

        /// <summary>Original first-line box used as the baseline anchor.</summary>
        public Rect Anchor { get; private init; }

        public Point[]? Quad { get; private init; }

        public double LocalWidth { get; private init; }

        public double LocalHeight { get; private init; }

        public TextLayout Layout { get; private init; }

        public Color Foreground { get; private init; }

        public TextWeightKind Weight { get; private init; }

        public Color? OutlineColor { get; private init; }

        public TextAlignment Alignment { get; private init; }

        public static DrawJob ForAxis(
            Rect paintBox,
            Rect anchor,
            TextLayout layout,
            Color fg,
            TextWeightKind weight,
            Color? outlineColor)
            => new DrawJob
            {
                Kind = DrawKind.Axis,
                Box = paintBox,
                Anchor = anchor,
                Layout = layout,
                Foreground = fg,
                Weight = weight,
                OutlineColor = outlineColor,
            };

        public static DrawJob ForParagraph(
            Rect block,
            Rect anchor,
            TextLayout layout,
            Color fg,
            TextWeightKind weight,
            TextAlignment alignment,
            Color? outlineColor)
            => new DrawJob
            {
                Kind = DrawKind.Paragraph,
                Box = block,
                Anchor = anchor,
                Layout = layout,
                Foreground = fg,
                Weight = weight,
                Alignment = alignment,
                OutlineColor = outlineColor,
            };

        public static DrawJob ForQuad(
            Point[] quad,
            double localW,
            double localH,
            TextLayout layout,
            Color fg,
            TextWeightKind weight,
            Color? outlineColor)
            => new DrawJob
            {
                Kind = DrawKind.Quad,
                Quad = quad,
                LocalWidth = localW,
                LocalHeight = localH,
                Layout = layout,
                Foreground = fg,
                Weight = weight,
                OutlineColor = outlineColor,
            };
    }
}
