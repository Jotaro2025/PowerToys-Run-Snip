// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Builds the glyph mask and original text style for one OCR box.
///
/// Background candidates are tried in order of quality: a least-squares plane fitted
/// to the ring around the box (flat surfaces and linear gradients), the interior
/// median (a pill/code-block color), then the ring median. The first candidate whose
/// ink fraction is plausible wins, which also avoids the inverted-mask failure when a
/// dense box makes the interior median land on the text color.
/// </summary>
internal static class TextMaskAnalyzer
{
    /// <summary>Smallest box side the analyzer will handle (pixels).</summary>
    internal const int MinBoxSide = 6;

    /// <summary>Above this ink fraction the "mask" is background/texture, not glyphs.</summary>
    internal const double MaxInkFraction = 0.55;

    /// <summary>Below this ink fraction there is nothing worth erasing.</summary>
    internal const double MinInkFraction = 0.004;

    /// <summary>Fewer core pixels than this cannot describe a text line.</summary>
    internal const int MinCorePixels = 12;

    /// <summary>Interior/ring background delta that marks a plate (pill, code block).</summary>
    internal const int PlateDelta = 12;

    /// <summary>Ring roughness (max-channel MAD) still treated as a flat surface.</summary>
    internal const int FlatRoughness = 4;

    private const int MinThreshold = 20;
    private const int MaxThreshold = 140;
    private const double MinContrastRatio = 2.5;
    private const int MaxInpaintRadius = 16;

    /// <summary>
    /// Analyzes <paramref name="box"/> in a BGRA32 buffer. Returns null when the box
    /// is too small to analyze; otherwise <see cref="TextMaskResult.IsUsable"/> says
    /// whether the mask may replace whole-box erase.
    /// </summary>
    public static TextMaskResult? TryBuild(
        ReadOnlySpan<byte> pixels,
        int stride,
        int width,
        int height,
        Rect box,
        IReadOnlyList<Rect>? charBoxes = null)
    {
        int x0 = Math.Clamp((int)Math.Floor(box.X), 0, width);
        int y0 = Math.Clamp((int)Math.Floor(box.Y), 0, height);
        int x1 = Math.Clamp((int)Math.Ceiling(box.Right), 0, width);
        int y1 = Math.Clamp((int)Math.Ceiling(box.Bottom), 0, height);
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw < MinBoxSide || rh < MinBoxSide)
        {
            return null;
        }

        int total = rw * rh;

        // Ring samples: both the flat median and the plane fit use them.
        var ring = new List<BackgroundSample>(160);
        ImageTranslateRenderer.CollectRingSamples(pixels, stride, width, height, box, ring);
        if (ring.Count < BackgroundPlane.MinSamples)
        {
            return null;
        }

        Color ringBg = MedianOf(ring);
        Color innerBg = MedianInside(pixels, stride, x0, y0, x1, y1);
        int innerRoughness = InteriorRoughness(pixels, stride, x0, y0, x1, y1, innerBg);
        int roughness = RingRoughness(ring, ringBg);
        var planeSamples = FilterRingOutliers(ring, ringBg, roughness);
        BackgroundPlane? plane = BackgroundPlane.Fit(planeSamples);

        // A plate only counts when the interior is actually a flat surface; on a noisy
        // photo the interior median differs from the ring by chance and must not turn
        // the fill into a flat patch. Also treat a flat interior whose ring clipped an
        // outer edge (outliers dropped) as a flat plate so it uses Solid fill.
        bool hasPlate = innerRoughness <= FlatRoughness
            && (MaxChannelDelta(innerBg, ringBg) >= PlateDelta || planeSamples.Count < ring.Count);

        // Candidates are scored rather than trusted blindly:
        //  · a detected plate (pill/code block) must use the interior color, because the
        //    ring plane describes the page *outside* the plate;
        //  · otherwise the plane is best (flat surfaces and gradients);
        //  · a dense box can push the interior median onto the ink itself, in which case
        //    its candidate is implausible and the plane/ring wins.
        var candidates = new List<EvaluatedCandidate>(3);
        byte[]? core = null;
        try
        {
            if (hasPlate)
            {
                candidates.Add(Evaluate(pixels, stride, x0, y0, rw, rh, total, new MaskCandidate(null, innerBg, usePlane: false)));
                if (plane != null)
                {
                    candidates.Add(Evaluate(pixels, stride, x0, y0, rw, rh, total, new MaskCandidate(plane, default, usePlane: true)));
                }
            }
            else
            {
                if (plane != null)
                {
                    candidates.Add(Evaluate(pixels, stride, x0, y0, rw, rh, total, new MaskCandidate(plane, default, usePlane: true)));
                }

                candidates.Add(Evaluate(pixels, stride, x0, y0, rw, rh, total, new MaskCandidate(null, innerBg, usePlane: false)));
            }

            if (MaxChannelDelta(innerBg, ringBg) >= 4)
            {
                candidates.Add(Evaluate(pixels, stride, x0, y0, rw, rh, total, new MaskCandidate(null, ringBg, usePlane: false)));
            }

            EvaluatedCandidate chosen = candidates[0];
            foreach (var candidate in candidates)
            {
                if (!candidate.Plausible)
                {
                    continue;
                }

                chosen = candidate;
                break;
            }

            byte[] chosenDistances = chosen.Distances;
            int chosenThreshold = chosen.Threshold;
            bool chosenUsePlane = chosen.Candidate.UsePlane;
            Color chosenBackground = chosenUsePlane
                ? chosen.Candidate.Plane!.At((x0 + x1) / 2, (y0 + y1) / 2)
                : chosen.Candidate.Background;

            // Core mask (before dilation): used for foreground color, stroke width, ink stats.
            core = ArrayPool<byte>.Shared.Rent(total);
            int coreCount = 0;
            for (int i = 0; i < total; i++)
            {
                if (chosenDistances[i] >= chosenThreshold)
                {
                    core[i] = 1;
                    coreCount++;
                }
                else
                {
                    core[i] = 0;
                }
            }

            coreCount = SuppressRules(core, rw, rh, coreCount);
            if (charBoxes != null && charBoxes.Count > 0)
            {
                coreCount = ScopeCoreToCharBoxes(core, x0, y0, rw, rh, charBoxes, coreCount);
            }

            bool isUsable = coreCount >= MinCorePixels
                && coreCount <= total * MaxInkFraction;

            (Color foreground, double strokeWidth) = ExtractForeground(
                pixels, stride, core, chosenDistances, chosenThreshold, coreCount, x0, y0, rw, rh, chosenBackground);

            // Dilation covers the anti-aliased fringe that fell below the threshold.
            byte[] mask = Dilate(core, rw, rh, out Int32Rect bounds, out int maskPixels);

            // On flat/plane backgrounds (e.g. white web pages), also include light tinted
            // inline-code pills (delta >= TintDelta) inside the box so ghost pills are not
            // left behind when the translated text is shorter than the original.
            if (charBoxes != null && charBoxes.Count > 0 && !hasPlate && roughness <= FlatRoughness)
            {
                IncludeInlineTintPills(
                    mask,
                    chosenDistances,
                    chosenThreshold,
                    rw,
                    rh,
                    ref bounds,
                    ref maskPixels);
            }

            MaskFillKind fillKind;
            if (chosenUsePlane)
            {
                fillKind = MaskFillKind.Plane;
            }
            else if (hasPlate || roughness <= FlatRoughness)
            {
                fillKind = MaskFillKind.Solid;
            }
            else
            {
                fillKind = MaskFillKind.Inpaint;
            }

            TextWeightKind weight = ClassifyWeight(coreCount, strokeWidth, rh);
            Color? outlineColor = DetectOutlineColor(
                fillKind,
                hasPlate,
                roughness,
                foreground,
                chosenBackground);

            return new TextMaskResult
            {
                Mask = mask,
                Width = rw,
                Height = rh,
                Left = x0,
                Top = y0,
                Background = chosenBackground,
                Foreground = foreground,
                Weight = weight,
                OutlineColor = outlineColor,
                InkFraction = (double)coreCount / total,
                HasPlate = hasPlate,
                Plane = chosenUsePlane ? chosen.Candidate.Plane : null,
                FillKind = fillKind,
                InpaintRadius = Math.Clamp((int)Math.Ceiling(strokeWidth) + 2, 4, MaxInpaintRadius),
                MaskPixelCount = maskPixels,
                Bounds = new Int32Rect(
                    x0 + bounds.X,
                    y0 + bounds.Y,
                    bounds.Width,
                    bounds.Height),
                IsUsable = isUsable,
            };
        }
        finally
        {
            if (core != null)
            {
                ArrayPool<byte>.Shared.Return(core);
            }

            foreach (var candidate in candidates)
            {
                if (candidate.Distances != null)
                {
                    ArrayPool<byte>.Shared.Return(candidate.Distances);
                }
            }
        }
    }

    private static EvaluatedCandidate Evaluate(
        ReadOnlySpan<byte> pixels,
        int stride,
        int x0,
        int y0,
        int rw,
        int rh,
        int total,
        MaskCandidate candidate)
    {
        Span<int> histogram = stackalloc int[256];
        byte[] distances = BuildDistances(
            pixels, stride, x0, y0, rw, rh, total, candidate, histogram);
        int threshold = Math.Clamp(Otsu(histogram, total), MinThreshold, MaxThreshold);
        int core = CountAtLeast(distances.AsSpan(0, total), threshold);
        double fraction = total == 0 ? 0 : (double)core / total;
        bool plausible = core >= MinCorePixels
            && fraction >= MinInkFraction
            && fraction <= MaxInkFraction;
        return new EvaluatedCandidate(candidate, distances, threshold, plausible);
    }

    private static byte[] BuildDistances(
        ReadOnlySpan<byte> pixels,
        int stride,
        int x0,
        int y0,
        int rw,
        int rh,
        int total,
        MaskCandidate candidate,
        Span<int> histogram)
    {
        byte[] distances = ArrayPool<byte>.Shared.Rent(total);
        for (int y = 0; y < rh; y++)
        {
            int row = (y0 + y) * stride;
            int local = y * rw;
            for (int x = 0; x < rw; x++)
            {
                int i = row + ((x0 + x) * 4);
                int distance = candidate.UsePlane
                    ? candidate.Plane!.Distance(pixels[i], pixels[i + 1], pixels[i + 2], x0 + x, y0 + y)
                    : MaxChannelDelta(pixels[i], pixels[i + 1], pixels[i + 2], candidate.Background);
                byte value = (byte)Math.Min(255, distance);
                distances[local + x] = value;
                histogram[value]++;
            }
        }

        return distances;
    }

    /// <summary>
    /// Median color of the most ink-like core pixels (top quarter by distance), which
    /// skips anti-aliased edges that would otherwise pull the color toward the background.
    /// </summary>
    private static (Color Foreground, double StrokeWidth) ExtractForeground(
        ReadOnlySpan<byte> pixels,
        int stride,
        byte[] core,
        byte[] distances,
        int threshold,
        int coreCount,
        int x0,
        int y0,
        int rw,
        int rh,
        Color background)
    {
        if (coreCount < 4)
        {
            return (ImageTranslateRenderer.ContrastingText(background), 0);
        }

        var inkPixels = new List<(int Distance, byte B, byte G, byte R)>(coreCount);
        int runs = 0;
        for (int y = 0; y < rh; y++)
        {
            bool previous = false;
            int row = (y0 + y) * stride;
            int local = y * rw;
            for (int x = 0; x < rw; x++)
            {
                bool isInk = core[local + x] != 0;
                if (isInk)
                {
                    int i = row + ((x0 + x) * 4);
                    inkPixels.Add((distances[local + x], pixels[i], pixels[i + 1], pixels[i + 2]));
                    if (!previous)
                    {
                        runs++;
                    }
                }

                previous = isInk;
            }
        }

        inkPixels.Sort((a, b) => b.Distance.CompareTo(a.Distance));
        int take = Math.Max(4, inkPixels.Count / 4);
        const int stackCap = 512;
        byte[]? rented = take > stackCap ? ArrayPool<byte>.Shared.Rent(take * 3) : null;
        try
        {
            Span<byte> rs = rented != null ? rented.AsSpan(0, take) : stackalloc byte[take];
            Span<byte> gs = rented != null ? rented.AsSpan(take, take) : stackalloc byte[take];
            Span<byte> bs = rented != null ? rented.AsSpan(take * 2, take) : stackalloc byte[take];
            for (int i = 0; i < take; i++)
            {
                bs[i] = inkPixels[i].B;
                gs[i] = inkPixels[i].G;
                rs[i] = inkPixels[i].R;
            }

            rs.Sort();
            gs.Sort();
            bs.Sort();
            int mid = take / 2;
            Color ink = Color.FromRgb(rs[mid], gs[mid], bs[mid]);

            double strokeWidth = runs > 0 ? (double)coreCount / runs : 0;

            // Keep the original color only when it reads clearly against the background;
            // otherwise black/white is safer than a low-contrast sampled hue.
            double ratio = ContrastRatio(ink, background);
            if (ratio < MinContrastRatio)
            {
                return (ImageTranslateRenderer.ContrastingText(background), strokeWidth);
            }

            return (ink, strokeWidth);
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static byte[] Dilate(byte[] core, int rw, int rh, out Int32Rect bounds, out int maskPixels)
    {
        var mask = new byte[rw * rh];
        int minX = rw, minY = rh, maxX = -1, maxY = -1;
        for (int y = 0; y < rh; y++)
        {
            for (int x = 0; x < rw; x++)
            {
                if (core[(y * rw) + x] == 0)
                {
                    continue;
                }

                int yStart = Math.Max(0, y - 1);
                int yEnd = Math.Min(rh - 1, y + 1);
                int xStart = Math.Max(0, x - 1);
                int xEnd = Math.Min(rw - 1, x + 1);
                for (int ny = yStart; ny <= yEnd; ny++)
                {
                    for (int nx = xStart; nx <= xEnd; nx++)
                    {
                        mask[(ny * rw) + nx] = 1;
                    }
                }

                if (x < minX)
                {
                    minX = x;
                }

                if (y < minY)
                {
                    minY = y;
                }

                if (x > maxX)
                {
                    maxX = x;
                }

                if (y > maxY)
                {
                    maxY = y;
                }
            }
        }

        if (maxX < 0)
        {
            bounds = Int32Rect.Empty;
            maskPixels = 0;
            return mask;
        }

        int left = Math.Max(0, minX - 1);
        int top = Math.Max(0, minY - 1);
        int right = Math.Min(rw, maxX + 2);
        int bottom = Math.Min(rh, maxY + 2);
        bounds = new Int32Rect(left, top, right - left, bottom - top);

        maskPixels = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            maskPixels += mask[i];
        }

        return mask;
    }

    private static int CountAtLeast(ReadOnlySpan<byte> distances, int threshold)
    {
        int count = 0;
        for (int i = 0; i < distances.Length; i++)
        {
            if (distances[i] >= threshold)
            {
                count++;
            }
        }

        return count;
    }

    private static int Otsu(ReadOnlySpan<int> histogram, int total)
    {
        double sum = 0;
        for (int i = 0; i < 256; i++)
        {
            sum += i * histogram[i];
        }

        double sumB = 0;
        double weightB = 0;
        double best = 0;
        int threshold = 0;
        for (int t = 0; t < 256; t++)
        {
            weightB += histogram[t];
            if (weightB == 0)
            {
                continue;
            }

            double weightF = total - weightB;
            if (weightF <= 0)
            {
                break;
            }

            sumB += t * histogram[t];
            double meanB = sumB / weightB;
            double meanF = (sum - sumB) / weightF;
            double between = weightB * weightF * (meanB - meanF) * (meanB - meanF);
            if (between > best)
            {
                best = between;
                threshold = t;
            }
        }

        return threshold;
    }

    private static Color MedianOf(IReadOnlyList<BackgroundSample> samples)
    {
        int n = samples.Count;
        const int stackCap = 512;
        Span<byte> rs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        Span<byte> gs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        Span<byte> bs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        for (int i = 0; i < n; i++)
        {
            rs[i] = samples[i].R;
            gs[i] = samples[i].G;
            bs[i] = samples[i].B;
        }

        rs.Sort();
        gs.Sort();
        bs.Sort();
        int mid = n / 2;
        return Color.FromRgb(rs[mid], gs[mid], bs[mid]);
    }

    /// <summary>Median color of the box interior, sampled on a 2-pixel grid.</summary>
    private static Color MedianInside(
        ReadOnlySpan<byte> pixels,
        int stride,
        int x0,
        int y0,
        int x1,
        int y1)
    {
        Span<int> histogramB = stackalloc int[256];
        Span<int> histogramG = stackalloc int[256];
        Span<int> histogramR = stackalloc int[256];
        int total = 0;
        for (int y = y0; y < y1; y += 2)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x += 2)
            {
                int i = row + (x * 4);
                histogramB[pixels[i]]++;
                histogramG[pixels[i + 1]]++;
                histogramR[pixels[i + 2]]++;
                total++;
            }
        }

        if (total == 0)
        {
            return Colors.White;
        }

        return Color.FromRgb(
            HistogramMedian(histogramR, total),
            HistogramMedian(histogramG, total),
            HistogramMedian(histogramB, total));
    }

    private static byte HistogramMedian(ReadOnlySpan<int> histogram, int total)
    {
        int target = total / 2;
        int cumulative = 0;
        for (int i = 0; i < 256; i++)
        {
            cumulative += histogram[i];
            if (cumulative > target)
            {
                return (byte)i;
            }
        }

        return 255;
    }

    /// <summary>
    /// Median absolute deviation of the box interior from its own median, sampled on a
    /// 2-pixel grid. Glyph pixels are a minority, so this measures the surface
    /// flatness rather than the text contrast.
    /// </summary>
    private static int InteriorRoughness(
        ReadOnlySpan<byte> pixels,
        int stride,
        int x0,
        int y0,
        int x1,
        int y1,
        Color median)
    {
        Span<int> histogram = stackalloc int[256];
        int total = 0;
        for (int y = y0; y < y1; y += 2)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x += 2)
            {
                int i = row + (x * 4);
                int delta = MaxChannelDelta(pixels[i], pixels[i + 1], pixels[i + 2], median);
                histogram[delta]++;
                total++;
            }
        }

        return total == 0 ? 0 : HistogramMedian(histogram, total);
    }

    /// <summary>Median absolute deviation of the ring samples (max channel, 0–255).</summary>
    private static int RingRoughness(IReadOnlyList<BackgroundSample> samples, Color median)
    {
        const int stackCap = 512;
        int n = samples.Count;
        Span<byte> deviations = n <= stackCap ? stackalloc byte[n] : new byte[n];
        for (int i = 0; i < n; i++)
        {
            deviations[i] = (byte)MaxChannelDelta(
                Color.FromRgb(samples[i].R, samples[i].G, samples[i].B),
                median);
        }

        deviations.Sort();
        return deviations[n / 2];
    }

    /// <summary>
    /// Drops ring samples that differ sharply from the ring median (borders, dividers,
    /// neighbouring lines) before fitting <see cref="BackgroundPlane"/>. Falls back to the
    /// full ring when too few inliers survive.
    /// </summary>
    internal static IReadOnlyList<BackgroundSample> FilterRingOutliers(
        IReadOnlyList<BackgroundSample> ring,
        Color ringMedian,
        int roughness)
    {
        if (ring.Count <= BackgroundPlane.MinSamples)
        {
            return ring;
        }

        int limit = Math.Max(28, roughness * 4);
        var filtered = new List<BackgroundSample>(ring.Count);
        for (int i = 0; i < ring.Count; i++)
        {
            var s = ring[i];
            if (MaxChannelDelta(s.B, s.G, s.R, ringMedian) <= limit)
            {
                filtered.Add(s);
            }
        }

        return filtered.Count >= BackgroundPlane.MinSamples ? filtered : ring;
    }

    /// <summary>
    /// Clears thin horizontal rules (underlines, table borders) and edge vertical borders
    /// from the core mask so they are preserved instead of erased as glyph strokes.
    /// </summary>
    internal static int SuppressRules(byte[] core, int rw, int rh, int coreCount)
    {
        if (rw < 12 || rh < 8 || coreCount <= 0)
        {
            return coreCount;
        }

        int rowInkMin = (int)Math.Ceiling(rw * 0.85);
        int neighborMax = (int)(rw * 0.40);
        for (int y = 0; y < rh; y++)
        {
            int rowStart = y * rw;
            int rowCount = 0;
            for (int x = 0; x < rw; x++)
            {
                rowCount += core[rowStart + x];
            }

            if (rowCount < rowInkMin)
            {
                continue;
            }

            bool sparseAbove = y == 0 || CountRowInk(core, rw, y - 1) <= neighborMax;
            bool sparseBelow = y == rh - 1 || CountRowInk(core, rw, y + 1) <= neighborMax;
            if (sparseAbove || sparseBelow)
            {
                for (int x = 0; x < rw; x++)
                {
                    if (core[rowStart + x] != 0)
                    {
                        core[rowStart + x] = 0;
                        coreCount--;
                    }
                }
            }
        }

        int colInkMin = (int)Math.Ceiling(rh * 0.85);
        int colNeighborMax = (int)(rh * 0.40);
        for (int x = 0; x < rw; x++)
        {
            if (x > 1 && x < rw - 2)
            {
                continue;
            }

            int colCount = CountColInk(core, rw, rh, x);
            if (colCount < colInkMin)
            {
                continue;
            }

            int adjX = x < 2 ? x + 1 : x - 1;
            if (adjX >= 0 && adjX < rw && CountColInk(core, rw, rh, adjX) <= colNeighborMax)
            {
                for (int y = 0; y < rh; y++)
                {
                    int idx = (y * rw) + x;
                    if (core[idx] != 0)
                    {
                        core[idx] = 0;
                        coreCount--;
                    }
                }
            }
        }

        return coreCount;
    }

    /// <summary>
    /// Restricts <paramref name="core"/> to pixels inside PaddleOCR CTC character boxes
    /// (inflated by 1.5 px) so inline icons, badges, or borders inside the line box
    /// are preserved untouched. Skipped if too few pixels survive (alignment mismatch).
    /// </summary>
    internal static int ScopeCoreToCharBoxes(
        byte[] core,
        int x0,
        int y0,
        int rw,
        int rh,
        IReadOnlyList<Rect> charBoxes,
        int coreCount)
    {
        if (charBoxes.Count == 0 || coreCount <= MinCorePixels)
        {
            return coreCount;
        }

        const double padX = 2.0;
        const double padY = 2.0;
        double edgePadX = Math.Max(5.0, rh * 0.35);
        int total = rw * rh;
        byte[]? keep = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            Array.Clear(keep, 0, total);
            for (int i = 0; i < charBoxes.Count; i++)
            {
                var cb = charBoxes[i];
                double leftPad = i == 0 ? edgePadX : padX;
                double rightPad = i == charBoxes.Count - 1 ? edgePadX : padX;
                int cx0 = Math.Clamp((int)Math.Floor(cb.Left - leftPad) - x0, 0, rw);
                int cy0 = Math.Clamp((int)Math.Floor(cb.Top - padY) - y0, 0, rh);
                int cx1 = Math.Clamp((int)Math.Ceiling(cb.Right + rightPad) - x0, 0, rw);
                int cy1 = Math.Clamp((int)Math.Ceiling(cb.Bottom + padY) - y0, 0, rh);
                for (int y = cy0; y < cy1; y++)
                {
                    int row = y * rw;
                    for (int x = cx0; x < cx1; x++)
                    {
                        keep[row + x] = 1;
                    }
                }
            }

            int kept = 0;
            for (int i = 0; i < total; i++)
            {
                if (core[i] != 0 && keep[i] != 0)
                {
                    kept++;
                }
            }

            if (kept < MinCorePixels)
            {
                return coreCount;
            }

            for (int i = 0; i < total; i++)
            {
                if (keep[i] == 0)
                {
                    core[i] = 0;
                }
            }

            return kept;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(keep);
        }
    }

    private static int CountRowInk(byte[] core, int rw, int y)
    {
        int rowStart = y * rw;
        int count = 0;
        for (int x = 0; x < rw; x++)
        {
            count += core[rowStart + x];
        }

        return count;
    }

    private static int CountColInk(byte[] core, int rw, int rh, int x)
    {
        int count = 0;
        for (int y = 0; y < rh; y++)
        {
            count += core[(y * rw) + x];
        }

        return count;
    }

    internal static TextWeightKind ClassifyWeight(int coreCount, double strokeWidth, int boxHeight)
    {
        if (coreCount >= 20 && strokeWidth >= Math.Max(2.8, 0.115 * boxHeight))
        {
            return TextWeightKind.Bold;
        }

        if (coreCount >= 16 && strokeWidth >= Math.Max(2.0, 0.085 * boxHeight))
        {
            return TextWeightKind.SemiBold;
        }

        return TextWeightKind.Normal;
    }

    internal static Color? DetectOutlineColor(
        MaskFillKind fillKind,
        bool hasPlate,
        int roughness,
        Color foreground,
        Color background)
    {
        bool noisyOrPhoto = fillKind == MaskFillKind.Inpaint || (!hasPlate && roughness > FlatRoughness);
        double contrast = ContrastRatio(foreground, background);
        if (!noisyOrPhoto && contrast >= 2.8)
        {
            return null;
        }

        if (contrast >= 4.5 && !noisyOrPhoto)
        {
            return null;
        }

        return RelativeLuminance(foreground) >= 0.45
            ? Color.FromArgb(145, 0, 0, 0)
            : Color.FromArgb(145, 255, 255, 255);
    }

    private static void IncludeInlineTintPills(
        byte[] mask,
        byte[] distances,
        int threshold,
        int rw,
        int rh,
        ref Int32Rect bounds,
        ref int maskPixels)
    {
        int minX = bounds.IsEmpty ? rw : bounds.X;
        int minY = bounds.IsEmpty ? rh : bounds.Y;
        int maxX = bounds.IsEmpty ? -1 : bounds.X + bounds.Width - 1;
        int maxY = bounds.IsEmpty ? -1 : bounds.Y + bounds.Height - 1;

        for (int y = 0; y < rh; y++)
        {
            int row = y * rw;
            for (int x = 0; x < rw; x++)
            {
                int idx = row + x;
                int d = distances[idx];
                if (mask[idx] == 0 && d >= ImageTranslateRenderer.TintDelta && d < threshold)
                {
                    mask[idx] = 1;
                    maskPixels++;
                    if (x < minX)
                    {
                        minX = x;
                    }

                    if (y < minY)
                    {
                        minY = y;
                    }

                    if (x > maxX)
                    {
                        maxX = x;
                    }

                    if (y > maxY)
                    {
                        maxY = y;
                    }
                }
            }
        }

        if (maxX >= minX && maxY >= minY)
        {
            bounds = new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }
    }

    private static int MaxChannelDelta(Color a, Color b)
        => Math.Max(
            Math.Abs(a.B - b.B),
            Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.R - b.R)));

    private static int MaxChannelDelta(byte b, byte g, byte r, Color reference)
        => Math.Max(
            Math.Abs(b - reference.B),
            Math.Max(Math.Abs(g - reference.G), Math.Abs(r - reference.R)));

    /// <summary>WCAG-style relative luminance contrast ratio (1–21).</summary>
    private static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double lighter = Math.Max(la, lb);
        double darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private readonly struct MaskCandidate
    {
        public MaskCandidate(BackgroundPlane? plane, Color background, bool usePlane)
        {
            Plane = plane;
            Background = background;
            UsePlane = usePlane;
        }

        public BackgroundPlane? Plane { get; }

        public Color Background { get; }

        public bool UsePlane { get; }
    }

    private readonly struct EvaluatedCandidate
    {
        public EvaluatedCandidate(MaskCandidate candidate, byte[] distances, int threshold, bool plausible)
        {
            Candidate = candidate;
            Distances = distances;
            Threshold = threshold;
            Plausible = plausible;
        }

        public MaskCandidate Candidate { get; }

        public byte[] Distances { get; }

        public int Threshold { get; }

        public bool Plausible { get; }
    }
}
