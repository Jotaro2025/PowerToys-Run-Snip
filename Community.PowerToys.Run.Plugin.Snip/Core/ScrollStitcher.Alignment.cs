// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

#pragma warning disable SA1117, SA1214, SA1316, SA1407, SA1503, SA1508, SA1512, SA1513, SA1515, SA1516, SA1518, SA1519

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Core;

public static partial class ScrollStitcher
{
    /// <summary>
    /// Lightweight full-frame identity check used during capture to auto-stop
    /// when the page no longer scrolls (same threshold as stitch FullDuplicate).
    /// Safe on any thread for <see cref="ScrollTilePixels"/>.
    /// </summary>
    internal static bool IsNearlyIdentical(ScrollTilePixels prev, ScrollTilePixels next)
    {
        if (prev is null || next is null) return false;
        if (prev.Width != next.Width || prev.Height != next.Height)
            return false;
        int width = prev.Width;
        int h = prev.Height;
        if (width <= 0 || h <= 0) return false;

        unsafe
        {
            fixed (byte* prevBase = prev.DangerousGetArray())
            fixed (byte* nextBase = next.DangerousGetArray())
            {
                double raw = ComputeRawMatchRatio(
                    prevBase, prev.Stride, h, 0,
                    nextBase, next.Stride, h, 0,
                    h, width, stepX: 1, stepY: 1, earlyExitBelow: 0.999);
                return raw >= 0.999;
            }
        }
    }

    /// <summary>UI STA only — prefer the <see cref="ScrollTilePixels"/> overload.</summary>
    internal static bool IsNearlyIdentical(WriteableBitmap prev, WriteableBitmap next)
    {
        if (prev is null || next is null) return false;
        if (prev.PixelWidth != next.PixelWidth || prev.PixelHeight != next.PixelHeight)
            return false;
        int width = prev.PixelWidth;
        int h = prev.PixelHeight;
        if (width <= 0 || h <= 0) return false;

        prev.Lock();
        next.Lock();
        try
        {
            unsafe
            {
                double raw = ComputeRawMatchRatio(
                    (byte*)prev.BackBuffer, prev.BackBufferStride, h, 0,
                    (byte*)next.BackBuffer, next.BackBufferStride, h, 0,
                    h, width, stepX: 1, stepY: 1, earlyExitBelow: 0.999);
                return raw >= 0.999;
            }
        }
        finally
        {
            next.Unlock();
            prev.Unlock();
        }
    }

    public static int MeasureTopSkip(WriteableBitmap prev, WriteableBitmap next, int hintPx = 0)
    {
        var (skip, _, relation) = AlignVerticalTilesLocked(prev, next, hintPx);
        if (relation is TileRelation.FullDuplicate or TileRelation.NoOverlap) return 0;
        return skip;
    }

    private static (int topSkip, string mode, TileRelation relation) AlignVerticalTilesLocked(
        WriteableBitmap prev, WriteableBitmap next, int scrollHintPx = 0)
    {
        int width = prev.PixelWidth;
        int prevH = prev.PixelHeight;
        int nextH = next.PixelHeight;
        if (prevH <= 0 || nextH <= 0 || width <= 0)
            return (0, "no-overlap", TileRelation.NoOverlap);

        prev.Lock();
        next.Lock();
        try
        {
            unsafe
            {
                return AlignVerticalTilesFromPointers(
                    (byte*)prev.BackBuffer, prev.BackBufferStride, prevH,
                    (byte*)next.BackBuffer, next.BackBufferStride, nextH,
                    width, scrollHintPx);
            }
        }
        finally
        {
            next.Unlock();
            prev.Unlock();
        }
    }

    internal static unsafe (int topSkip, string mode) DeduceTopSkipFromPointers(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int estimatedScrollPxPerTile)
    {
        var (skip, mode, _) = AlignVerticalTilesFromPointers(
            prevBase, prevStride, prevH, nextBase, nextStride, nextH, width, estimatedScrollPxPerTile);
        return (skip, mode);
    }

    internal static unsafe (int topSkip, string mode, TileRelation relation) AlignVerticalTilesFromPointers(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int scrollHintPx = 0)
    {
        var res = AlignVerticalTilesWithFooterFromPointers(
            prevBase, prevStride, prevH,
            nextBase, nextStride, nextH,
            width, scrollHintPx);
        return (res.TopSkip, res.Mode, res.Relation);
    }

    internal static unsafe TileAlignment AlignVerticalTilesWithFooterFromPointers(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int scrollHintPx = 0)
    {
        if (prevH <= 0 || nextH <= 0 || width <= 0)
            return new TileAlignment(0, "no-overlap", TileRelation.NoOverlap, 0);

        int h = Math.Min(prevH, nextH);
        int maxDh = h - MinPartialOverlapPx;
        if (maxDh < MinPartialOverlapPx)
            return new TileAlignment(0, "no-overlap", TileRelation.NoOverlap, 0);

        // FullDuplicate：两 tile 同行逐像素几乎相同（Raw≥99.9%），说明滚动未生效或重复截图。
        double rawIdentical = ComputeRawMatchRatio(
            prevBase, prevStride, prevH, 0,
            nextBase, nextStride, nextH, 0,
            h, width, stepX: 1, stepY: 1);
        if (rawIdentical >= 0.999)
            return new TileAlignment(nextH, "raw-dup", TileRelation.FullDuplicate, 0);

        // Exclude static left/right sidebars or scrollbars so stationary chrome does not bias dh=0 / false matches.
        DetectScrollableColumnBounds(
            prevBase, prevStride, nextBase, nextStride, h, width,
            out int activeX0, out int activeWidth);
        byte* activePrevBase = prevBase + (activeX0 * 4);
        byte* activeNextBase = nextBase + (activeX0 * 4);

        // If the scrollable interior is itself identical while only a tiny dynamic widget changed, treat as duplicate.
        if (activeWidth < width)
        {
            double activeIdentical = ComputeRawMatchRatio(
                activePrevBase, prevStride, prevH, 0,
                activeNextBase, nextStride, nextH, 0,
                h, activeWidth, stepX: 1, stepY: 1);
            if (activeIdentical >= 0.999)
                return new TileAlignment(nextH, "raw-dup", TileRelation.FullDuplicate, 0);
        }

        // Detect static bottom sticky-footer rows so they neither skew overlap scoring nor repeat across mid tiles.
        int stickyFooterRows = DetectStickyBottomRows(
            activePrevBase, prevStride, activeNextBase, nextStride, h, activeWidth);
        int usableH = h - stickyFooterRows;
        int usableMaxDh = usableH - MinPartialOverlapPx;
        if (usableMaxDh < MinPartialOverlapPx)
        {
            stickyFooterRows = 0;
            usableH = h;
            usableMaxDh = maxDh;
        }

        int effectiveHint = scrollHintPx;
        List<int> candidates;
        string modeTag;

        if (scrollHintPx > 0)
        {
            // 有 hint 时跳过 FFT——hint 窗口 + SAD 已足够，FFT 是 tile#1 无 hint 时的冷启动路径。
            modeTag = "hint";
            candidates = BuildHintWindowCandidates(usableMaxDh, scrollHintPx);
        }
        else
        {
            var phase = ScrollPhaseCorrelator.EstimateVerticalShift(
                activePrevBase, prevStride, usableH, activeNextBase, nextStride, usableH,
                activeWidth, MinPartialOverlapPx, usableMaxDh, scrollHintPx: 0);
            effectiveHint = phase.Success ? phase.Dh : 0;
            modeTag = phase.Success ? "fft" : "fft-scan";
            candidates = BuildAllDhCandidates(usableMaxDh);
        }

        var finals = ScoreAndClassify(
            activePrevBase, prevStride, usableH, activeNextBase, nextStride, usableH,
            activeWidth, usableH, usableMaxDh, effectiveHint, candidates, modeTag);

        if (finals.relation == TileRelation.NoOverlap && scrollHintPx > 0)
        {
            SnipVerbose.Scroll(
                $"[stitch] hint-fallback: dh={scrollHintPx} (avoid full-tile stack after weak match)");
            return new TileAlignment(h - scrollHintPx, "hint-fallback", TileRelation.PartialOverlap, stickyFooterRows);
        }

        if (finals.relation == TileRelation.PartialOverlap)
        {
            int bestDh = usableH - finals.topSkip;
            return new TileAlignment(h - bestDh, finals.mode, TileRelation.PartialOverlap, stickyFooterRows);
        }

        return new TileAlignment(finals.topSkip, finals.mode, finals.relation, 0);
    }

    /// <summary>
    /// Detects stationary left/right columns (e.g. fixed navigation sidebars or scrollbars)
    /// that remain unchanged at dh=0 while the central viewport scrolls.
    /// </summary>
    internal static unsafe void DetectScrollableColumnBounds(
        byte* prevBase, int prevStride,
        byte* nextBase, int nextStride,
        int h, int width,
        out int activeX0, out int activeWidth)
    {
        activeX0 = 0;
        activeWidth = width;
        if (width < 24 || h < 8)
        {
            return;
        }

        int maxSideTrim = width * 2 / 5;
        int stepY = Math.Max(1, h / 32);

        int leftStatic = 0;
        for (int x = 0; x < maxSideTrim; x++)
        {
            if (IsColumnStatic(prevBase, prevStride, nextBase, nextStride, h, x, stepY))
            {
                leftStatic = x + 1;
            }
            else
            {
                break;
            }
        }

        int rightStatic = 0;
        for (int i = 0; i < maxSideTrim; i++)
        {
            int x = width - 1 - i;
            if (x <= leftStatic)
            {
                break;
            }

            if (IsColumnStatic(prevBase, prevStride, nextBase, nextStride, h, x, stepY))
            {
                rightStatic = i + 1;
            }
            else
            {
                break;
            }
        }

        int candidateWidth = width - leftStatic - rightStatic;
        if (candidateWidth >= Math.Max(12, width / 4) && (leftStatic > 0 || rightStatic > 0))
        {
            activeX0 = leftStatic;
            activeWidth = candidateWidth;
        }
    }

    private static unsafe bool IsColumnStatic(
        byte* prevBase, int prevStride,
        byte* nextBase, int nextStride,
        int h, int x, int stepY)
    {
        int matches = 0;
        int total = 0;
        int byteOffset = x * 4;
        for (int y = 0; y < h; y += stepY)
        {
            byte* p = prevBase + ((long)y * prevStride) + byteOffset;
            byte* n = nextBase + ((long)y * nextStride) + byteOffset;
            total++;
            if (p[0] == n[0] && p[1] == n[1] && p[2] == n[2])
            {
                matches++;
            }
        }

        return total > 0 && (double)matches / total >= 0.96;
    }

    /// <summary>
    /// Detects stationary bottom rows (e.g. sticky footer / status bar) that stay identical at dh=0
    /// while the viewport above them scrolls.
    /// </summary>
    internal static unsafe int DetectStickyBottomRows(
        byte* prevBase, int prevStride,
        byte* nextBase, int nextStride,
        int h, int width)
    {
        const int minStickyRows = 4;
        if (h < 24 || width < 8)
        {
            return 0;
        }

        int maxFooter = Math.Min(h / 4, 160);
        int footerRows = 0;
        for (int r = 1; r <= maxFooter; r++)
        {
            int y = h - r;
            double rowMatch = ComputeRawMatchRatio(
                prevBase, prevStride, h, y,
                nextBase, nextStride, h, y,
                1, width, stepX: 1, stepY: 1);
            if (rowMatch >= 0.985)
            {
                footerRows = r;
            }
            else
            {
                break;
            }
        }

        if (footerRows < minStickyRows)
        {
            return 0;
        }

        int bodyH = h - footerRows;
        double bodyMatchAtZero = ComputeRawMatchRatio(
            prevBase, prevStride, h, 0,
            nextBase, nextStride, h, 0,
            bodyH, width, stepX: 2, stepY: 2);
        if (bodyMatchAtZero >= 0.85)
        {
            return 0;
        }

        // Guard against uniform background margins at the bottom: a true sticky footer differs
        // from the content band immediately above it in the same frame.
        int aboveStart = Math.Max(0, bodyH - footerRows);
        double selfSimilarityAbove = ComputeRawMatchRatio(
            prevBase, prevStride, h, aboveStart,
            prevBase, prevStride, h, bodyH,
            footerRows, width, stepX: 1, stepY: 1);
        if (selfSimilarityAbove >= 0.95)
        {
            return 0;
        }

        return footerRows;
    }

    private static List<int> BuildHintWindowCandidates(int maxDh, int scrollHintPx)
    {
        int slack = Math.Max(SeamBandMinRows, (int)(scrollHintPx * ScrollHintSlackRatio));
        int lo = Math.Max(MinPartialOverlapPx, scrollHintPx - slack);
        int hi = Math.Min(maxDh, scrollHintPx + slack);
        var list = new List<int>(Math.Max(0, hi - lo + 1));
        for (int dh = lo; dh <= hi; dh++)
            list.Add(dh);
        return list;
    }

    private static unsafe (int topSkip, string mode, TileRelation relation) ScoreAndClassify(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int h, int maxDh, int effectiveHint,
        List<int> candidates, string modeTag)
    {
        DhMetrics[] finals = ScoreCandidatesAdaptive(
            prevBase, prevStride, prevH, nextBase, nextStride, nextH,
            width, h, effectiveHint, candidates, maxDh);

        var result = TryClassify(finals, h, modeTag, effectiveHint);
        if (result.relation != TileRelation.NoOverlap && IsViable(finals, effectiveHint))
            return result;

        if (candidates.Count >= maxDh - MinPartialOverlapPx)
            return result;

        SnipVerbose.Scroll($"[stitch] rescan full dh range (was {modeTag}, viable={IsViable(finals, effectiveHint)})");
        finals = ScoreCandidatesAdaptive(
            prevBase, prevStride, prevH, nextBase, nextStride, nextH,
            width, h, effectiveHint, BuildAllDhCandidates(maxDh), maxDh);
        return TryClassify(finals, h, "rescan", effectiveHint);
    }

    /// <summary>大窗口先 step=2 粗搜，再对 top-K 做 step=1 精修。</summary>
    private static unsafe DhMetrics[] ScoreCandidatesAdaptive(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int h, int scrollHintPx, IReadOnlyList<int> candidates, int maxDh)
    {
        if (candidates.Count <= CoarseCandidateThreshold)
        {
            return ScoreCandidates(
                prevBase, prevStride, prevH, nextBase, nextStride, nextH,
                width, h, scrollHintPx, candidates, stepX: 1, stepY: 1);
        }

        var coarse = ScoreCandidates(
            prevBase, prevStride, prevH, nextBase, nextStride, nextH,
            width, h, scrollHintPx, candidates, stepX: 2, stepY: 2);
        if (coarse.Length == 0)
            return coarse;

        var refineSet = new SortedSet<int>();
        foreach (var m in coarse.Take(CoarseTopK))
        {
            for (int dh = m.Dh - RefineRadiusPx; dh <= m.Dh + RefineRadiusPx; dh++)
            {
                if (dh >= MinPartialOverlapPx && dh <= maxDh)
                    refineSet.Add(dh);
            }
        }
        if (refineSet.Count == 0)
            return coarse;

        return ScoreCandidates(
            prevBase, prevStride, prevH, nextBase, nextStride, nextH,
            width, h, scrollHintPx, refineSet.ToList(), stepX: 1, stepY: 1);
    }

    private static (int topSkip, string mode, TileRelation relation) TryClassify(
        DhMetrics[] finals, int h, string modeTag, int scrollHintPx)
    {
        if (finals.Length == 0)
            return (0, "no-overlap", TileRelation.NoOverlap);
        return ClassifyFromMetrics(finals, h, modeTag, scrollHintPx);
    }

    private static List<int> BuildAllDhCandidates(int maxDh)
    {
        var list = new List<int>(maxDh);
        for (int dh = MinPartialOverlapPx; dh <= maxDh; dh++)
            list.Add(dh);
        return list;
    }

    private static bool IsViable(DhMetrics[] ranked, int scrollHintPx)
    {
        if (ranked.Length == 0) return false;
        var top = ranked[0];
        return top.EdgeText >= MinPartialMatchRatio
               || top.TextEdge >= MinPartialMatchRatio
               || top.EdgeSad >= MinPartialMatchRatio
               || top.Sad >= MinPartialMatchRatio
               || top.Score(scrollHintPx) >= MinPartialMatchRatio * 1000.0;
    }

    private static int SeamBandRows(int overlapRows)
        => overlapRows <= 0 ? 0 : Math.Min(overlapRows, SeamBandMaxRows);

    private static unsafe DhMetrics[] ScoreCandidates(
        byte* prevBase, int prevStride, int prevH,
        byte* nextBase, int nextStride, int nextH,
        int width, int h, int scrollHintPx, IReadOnlyList<int> candidates,
        int stepX, int stepY)
    {
        // Materialize luma planes once per tile pair: every SAD/TextEdge metric
        // for every candidate then reads one byte per pixel instead of
        // recomputing the 3-channel luminance (6+ multiplies) on every pass.
        // The planes are large (width × height, ~5 MB per 1440p tile), so reuse
        // a per-thread buffer instead of allocating two LOH arrays per tile.
        byte[] lumaPrev = BuildLumaPlane(prevBase, prevStride, prevH, width, ref _lumaPrevCache);
        byte[] lumaNext = BuildLumaPlane(nextBase, nextStride, nextH, width, ref _lumaNextCache);

        var metrics = new DhMetrics[candidates.Count];
        Parallel.For(0, candidates.Count, i =>
        {
            int dh = candidates[i];
            int overlapRows = h - dh;
            if (overlapRows < MinPartialOverlapPx)
            {
                metrics[i] = new DhMetrics { Dh = dh };
                return;
            }
            int band = SeamBandRows(overlapRows);
            int edgeStart = overlapRows - band;
            metrics[i] = new DhMetrics
            {
                Dh = dh,
                Raw = ComputeRawMatchRatio(
                    prevBase, prevStride, prevH, dh,
                    nextBase, nextStride, nextH, 0,
                    overlapRows, width, stepX, stepY),
                Sad = ComputeSadMatchRatioLuma(
                    lumaPrev, lumaNext, prevH, dh, nextH, 0,
                    overlapRows, width, stepX, stepY),
                EdgeRaw = ComputeRawMatchRatio(
                    prevBase, prevStride, prevH, dh + edgeStart,
                    nextBase, nextStride, nextH, edgeStart,
                    band, width, stepX, Math.Max(1, stepY)),
                EdgeSad = ComputeSadMatchRatioLuma(
                    lumaPrev, lumaNext, prevH, dh + edgeStart, nextH, edgeStart,
                    band, width, stepX, Math.Max(1, stepY)),
                TextEdge = ComputeTextEdgeMatchRatioLuma(
                    lumaPrev, lumaNext, prevH, dh, nextH, 0,
                    overlapRows, width, stepX, stepY),
                EdgeText = ComputeTextEdgeMatchRatioLuma(
                    lumaPrev, lumaNext, prevH, dh + edgeStart, nextH, edgeStart,
                    band, width, stepX, Math.Max(1, stepY)),
            };
        });
        return metrics
            .OrderByDescending(m => m.Score(scrollHintPx))
            .ThenByDescending(m => m.EdgeText)
            .ThenByDescending(m => m.TextEdge)
            .ThenByDescending(m => m.EdgeSad)
            .ThenByDescending(m => m.Dh)
            .ToArray();
    }

    /// <summary>
    /// One luma byte per pixel, row-major with a compact width stride (no stride
    /// gaps). Same 299/587/114 weights as the old RowLum, exact integer match.
    /// </summary>
    private static unsafe byte[] BuildLumaPlane(byte* basePtr, int stride, int height, int width, ref byte[]? cache)
    {
        int length = checked(width * height);
        if (cache == null || cache.Length < length)
        {
            cache = new byte[length];
        }

        var plane = cache;
        fixed (byte* dst = plane)
        {
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + ((long)y * stride);
                byte* dRow = dst + ((long)y * width);
                for (int x = 0; x < width; x++)
                {
                    int o = x * 4;
                    dRow[x] = (byte)((299 * row[o + 2] + 587 * row[o + 1] + 114 * row[o]) / 1000);
                }
            }
        }

        return plane;
    }

    private static double ComputeSadMatchRatioLuma(
        byte[] lumaPrev, byte[] lumaNext,
        int prevH, int prevStartY, int nextH, int nextStartY,
        int overlapRows, int width, int stepX, int stepY)
    {
        long sad = 0;
        int total = 0;

        for (int r = 0; r < overlapRows; r += stepY)
        {
            int py = prevStartY + r;
            int ny = nextStartY + r;
            if (py >= prevH || ny >= nextH) continue;

            int prevOff = py * width;
            int nextOff = ny * width;
            for (int x = 0; x < width; x += stepX)
            {
                total++;
                int d = Math.Abs(lumaPrev[prevOff + x] - lumaNext[nextOff + x]);
                sad += d <= SadMatchTolerance ? 0 : d - SadMatchTolerance;
            }
        }
        if (total == 0) return 0;
        double meanSad = (double)sad / total;
        return Math.Clamp(1.0 - meanSad / 64.0, 0, 1);
    }

    private static double ComputeTextEdgeMatchRatioLuma(
        byte[] lumaPrev, byte[] lumaNext,
        int prevH, int prevStartY, int nextH, int nextStartY,
        int overlapRows, int width, int stepX, int stepY)
    {
        if (width < 2) return 0;
        int matches = 0;
        int total = 0;

        for (int r = 0; r < overlapRows; r += stepY)
        {
            int py = prevStartY + r;
            int ny = nextStartY + r;
            if (py >= prevH || ny >= nextH) continue;

            int prevOff = py * width;
            int nextOff = ny * width;
            for (int x = 0; x < width - 1; x += stepX)
            {
                int edgeP = lumaPrev[prevOff + x + 1] - lumaPrev[prevOff + x];
                int edgeN = lumaNext[nextOff + x + 1] - lumaNext[nextOff + x];
                total++;
                if (Math.Abs(edgeP - edgeN) <= TextEdgeTolerance)
                    matches++;
            }
        }
        return total > 0 ? (double)matches / total : 0;
    }

    private static (int topSkip, string mode, TileRelation relation) ClassifyFromMetrics(
        DhMetrics[] ranked, int h, string modeTag, int scrollHintPx)
    {
        // ranked 已在 ScoreCandidates 排好序，避免重复 LINQ。
        double maxEdgeText = ranked[0].EdgeText;
        double maxText = ranked[0].TextEdge;
        double maxEdgeSad = ranked[0].EdgeSad;
        for (int i = 1; i < ranked.Length; i++)
        {
            if (ranked[i].EdgeText > maxEdgeText) maxEdgeText = ranked[i].EdgeText;
            if (ranked[i].TextEdge > maxText) maxText = ranked[i].TextEdge;
            if (ranked[i].EdgeSad > maxEdgeSad) maxEdgeSad = ranked[i].EdgeSad;
        }
        double softFloor = scrollHintPx > 0 ? SoftPartialMatchRatio : MinPartialMatchRatio;

        if (maxEdgeText < softFloor && maxText < softFloor && maxEdgeSad < softFloor)
        {
            SnipVerbose.Scroll($"[stitch] no-overlap: text={maxText:F3} edgeSad={maxEdgeSad:F3} edgeText={maxEdgeText:F3}");
            return (0, "no-overlap", TileRelation.NoOverlap);
        }

        double ratioFloor = Math.Max(softFloor, Math.Max(maxEdgeText, maxText) - PeakRatioTolerance);

        var viable = ranked
            .Where(m => m.EdgeText >= ratioFloor || m.TextEdge >= ratioFloor
                        || m.EdgeSad >= ratioFloor || m.Sad >= ratioFloor)
            .ToArray();
        if (viable.Length == 0)
        {
            // 弱匹配：有 hint 时取 hint 窗口内得分最高者，避免整 tile 叠加。
            if (scrollHintPx > 0)
            {
                var softBest = ranked[0];
                int softSkip = h - softBest.Dh;
                SnipVerbose.Scroll(
                    $"[stitch] partial-soft: dh={softBest.Dh} skip={softSkip} edgeText={softBest.EdgeText:F3} text={softBest.TextEdge:F3} hint={scrollHintPx} mode={modeTag}");
                return (softSkip, modeTag + "-soft", TileRelation.PartialOverlap);
            }
            SnipVerbose.Scroll($"[stitch] no-overlap: floor={ratioFloor:F3} maxEdgeSad={maxEdgeSad:F3}");
            return (0, "no-overlap", TileRelation.NoOverlap);
        }

        int bestDh = viable[0].Dh;
        if (scrollHintPx > 0)
        {
            double slack = Math.Max(SeamBandMinRows, scrollHintPx * ScrollHintSlackRatio);
            var hinted = viable
                .Where(m => Math.Abs(m.Dh - scrollHintPx) <= slack)
                .OrderByDescending(m => m.Score(scrollHintPx))
                .ThenByDescending(m => m.EdgeText)
                .ThenByDescending(m => m.TextEdge)
                .ToArray();
            if (hinted.Length > 0)
                bestDh = hinted[0].Dh;
        }

        double peakRaw = viable.Max(m => m.EdgeRaw);
        var bestRawDh = viable.OrderByDescending(m => m.EdgeRaw).First().Dh;
        var bestCandidate = viable.First(m => m.Dh == bestDh);
        if (peakRaw > 0 && bestCandidate.EdgeRaw < peakRaw * RawPeakMinFraction)
            bestDh = bestRawDh;

        var best = viable.First(m => m.Dh == bestDh);
        int topSkip = h - bestDh;
        SnipVerbose.Scroll(
            $"[stitch] partial: dh={bestDh} skip={topSkip} edgeText={best.EdgeText:F3} text={best.TextEdge:F3} sad={best.EdgeSad:F3} raw={best.EdgeRaw:F3} hint={scrollHintPx} mode={modeTag}");
        return (topSkip, modeTag, TileRelation.PartialOverlap);
    }

    /// <summary>
    /// Compare horizontal luminance edges — sensitive to text strokes, ignores flat backgrounds.
    /// </summary>
    private static unsafe double ComputeRawMatchRatio(
        byte* prevBase, int prevStride, int prevH, int prevStartY,
        byte* nextBase, int nextStride, int nextH, int nextStartY,
        int overlapRows, int width, int stepX, int stepY,
        double earlyExitBelow = 0.0)
    {
        int matches = 0;
        int total = 0;
        // Early-exit budget: once mismatches exceed what the threshold allows,
        // the final ratio can only fall below it — stop scanning (duplicate-tile
        // checks on visibly different frames previously paid a full pass).
        long maxMismatches = earlyExitBelow > 0
            ? (long)(overlapRows / Math.Max(1, stepY) * ((width + stepX - 1) / stepX) * (1.0 - earlyExitBelow)) + 1
            : long.MaxValue;

        for (int r = 0; r < overlapRows; r += stepY)
        {
            int py = prevStartY + r;
            int ny = nextStartY + r;
            if (py >= prevH || ny >= nextH) continue;

            byte* prevRow = prevBase + (long)py * prevStride;
            byte* nextRow = nextBase + (long)ny * nextStride;
            for (int x = 0; x < width; x += stepX)
            {
                total++;
                int o = x * 4;
                if (prevRow[o] == nextRow[o]
                    && prevRow[o + 1] == nextRow[o + 1]
                    && prevRow[o + 2] == nextRow[o + 2])
                {
                    matches++;
                }
                else if (total - matches > maxMismatches)
                {
                    return (double)matches / total;
                }
            }
        }
        return total > 0 ? (double)matches / total : 0;
    }
}
