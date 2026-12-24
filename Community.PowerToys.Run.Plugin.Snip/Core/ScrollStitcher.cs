// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

// Adapted from LdotJdot/TDS (MIT) ScreenShot ScrollStitcher for WPF WriteableBitmap.
#pragma warning disable SA1117, SA1214, SA1316, SA1407, SA1503, SA1508, SA1512, SA1513, SA1515, SA1516, SA1518, SA1519

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip;

namespace Community.PowerToys.Run.Plugin.Snip.Core;

public static partial class ScrollStitcher
{
    /// <summary>
    /// Hard cap on stitched output height (px). Capture auto-stops near it;
    /// stitch truncates beyond it. Aligned with the history-reopen edge cap
    /// (<c>ImageFileLoader.MaxImageEdge</c>, pinned by unit test) so a
    /// stitched capture can always be reopened from history.
    /// </summary>
    public const int MaxStitchedHeightPx = 32767;

    /// <summary>
    /// Hard cap on stitched BGRA buffer size (bytes): 100 MP × 4, aligned
    /// with the history-reopen pixel cap (<c>ImageFileLoader.MaxImagePixels</c>,
    /// pinned by unit test). The previous 512 MB cap produced stitches over
    /// the reopen limit (recorded nowhere, unopenable from history) and a
    /// larger host-process peak: retained tiles + stitch buffer + bitmap.
    /// </summary>
    public const long MaxStitchedBytes = 100_000_000L * 4;

    /// <summary>Effective max output height for a given tile width (min of px cap and byte cap).</summary>
    public static int ResolveMaxStitchedHeight(int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        long byBytes = MaxStitchedBytes / CaptureBuffers.BgraStride(width);
        return (int)Math.Max(1, Math.Min(MaxStitchedHeightPx, byBytes));
    }

    /// <summary>
    /// Cached pairwise vertical alignment result between two consecutive tiles.
    /// Computed during capture so final stitching can reuse it without re-running FFT/SAD scans.
    /// </summary>
    internal readonly record struct TileAlignment(
        int TopSkip,
        string Mode,
        TileRelation Relation,
        int StickyBottomRows = 0)
    {
        public int ContributedRows(int tileHeight) => Relation switch
        {
            TileRelation.FullDuplicate => 0,
            TileRelation.NoOverlap => tileHeight,
            _ => Math.Max(0, tileHeight - TopSkip),
        };
    }

    /// <summary>
    /// Aligns <paramref name="prev"/> and <paramref name="next"/> and returns a reusable <see cref="TileAlignment"/>.
    /// </summary>
    internal static TileAlignment AlignTiles(ScrollTilePixels prev, ScrollTilePixels next, int scrollHintPx = 0)
    {
        ArgumentNullException.ThrowIfNull(prev);
        ArgumentNullException.ThrowIfNull(next);
        return AlignVerticalTilesPixelsWithFooter(prev, next, scrollHintPx);
    }

    /// <summary>
    /// Rows <paramref name="next"/> would add below <paramref name="prev"/> (0 for full duplicate).
    /// Thread-pool safe; used during capture to track the projected stitched height.
    /// </summary>
    internal static int EstimateContributedRows(ScrollTilePixels prev, ScrollTilePixels next, int scrollHintPx = 0)
    {
        return AlignTiles(prev, next, scrollHintPx).ContributedRows(next.Height);
    }

    public sealed class StitchOffset
    {
        public int TileIndex { get; init; }
        public int TopSkip { get; init; }
        public int RowsContributed { get; init; }
        public int DestY { get; init; }
        public string Mode { get; init; } = "anchor";
    }

    /// <summary>BGRA stitch output — materialize with <see cref="ToWriteableBitmap"/> on the UI STA.</summary>
    public sealed class PixelStitchResult : IDisposable
    {
        private byte[]? _pixels;
        private bool _rented;
        private bool _disposed;

        public required byte[] Pixels
        {
            get => _pixels!;
            init { _pixels = value; }
        }

        public required int Width { get; init; }

        public required int Height { get; init; }

        public required int Stride { get; init; }

        public required IReadOnlyList<StitchOffset> Offsets { get; init; }

        public required int TotalHeight { get; init; }

        /// <summary>True when output was clipped at <see cref="ResolveMaxStitchedHeight"/>.</summary>
        public bool Truncated { get; init; }

        public bool RentedFromPool
        {
            get => _rented;
            init => _rented = value;
        }

        /// <summary>UI STA only.</summary>
        public WriteableBitmap ToWriteableBitmap()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var tile = new ScrollTilePixels(_pixels!, Width, Height, Stride, rentedFromPool: false);
            try
            {
                return tile.ToWriteableBitmap();
            }
            finally
            {
                // Detach so ScrollTilePixels.Dispose does not clear our array.
                // ScrollTilePixels only Returns to pool when rentedFromPool is true.
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_rented && _pixels != null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(_pixels);
            }

            _pixels = null;
        }
    }

    public sealed class StitchResult
    {
        public required WriteableBitmap Bitmap { get; init; }
        public required IReadOnlyList<StitchOffset> Offsets { get; init; }
        public required int TotalHeight { get; init; }
    }

    internal enum TileRelation
    {
        FullDuplicate,
        NoOverlap,
        PartialOverlap,
    }

    private const int MinPartialOverlapPx = 4;
    private const double MinPartialMatchRatio = 0.82;
    private const double PeakRatioTolerance = 0.06;
    private const double RawPeakMinFraction = 0.95;
    private const int SadMatchTolerance = 14;
    /// <summary>水平边缘差分匹配容差，用于 TextEdge/EdgeText——区分重复文件夹行与真实滚动重叠。</summary>
    private const int TextEdgeTolerance = 4;

    private const int RefineRadiusPx = 2;
    /// <summary>hint 窗口候选超过此数时先做 step=2 粗搜，再对 top-K 全分辨率精修。</summary>
    private const int CoarseCandidateThreshold = 36;
    private const int CoarseTopK = 5;
    /// <summary>低于此 contrib 的 dh 不写入 scrollHint，避免 tile#1 的 dh=7 之类误估污染后续。</summary>
    private const int MinHintContribPx = 16;
    /// <summary>卡片流等弱纹理场景：全局峰值低于主阈值但仍可接受时的下限。</summary>
    private const double SoftPartialMatchRatio = 0.72;

    private const int SeamBandMaxRows = 56;
    private const int SeamBandMinRows = 12;
    private const double ScrollHintPenaltyPerPx = 2.5;
    private const double ScrollHintSlackRatio = 0.35;

    /// <summary>
    /// Per-thread luma scratch reused across tile pairs. The planes are large
    /// (width × height, ~5 MB at 1440p) and rebuilt for every pair; caching them
    /// keeps stitching off the LOH after the first pair.
    /// </summary>
    [ThreadStatic]
    private static byte[]? _lumaPrevCache;

    [ThreadStatic]
    private static byte[]? _lumaNextCache;

    private readonly struct DhMetrics
    {
        public int Dh { get; init; }
        public double Raw { get; init; }
        public double Sad { get; init; }
        public double EdgeSad { get; init; }
        public double EdgeRaw { get; init; }
        public double TextEdge { get; init; }
        public double EdgeText { get; init; }
    /// <summary>
        /// EdgeText/TextEdge 主导；SAD/Raw 为连续灰度信号，无二值化量化误差。
    /// </summary>
        public double Score(int scrollHintPx)
        {
            double baseScore = EdgeText * 2200.0 + TextEdge * 600.0
                               + EdgeSad * 150.0 + Sad * 80.0
                               + EdgeRaw * 400.0 + Raw * 120.0;
            if (scrollHintPx <= 0) return baseScore;
            double slack = Math.Max(SeamBandMinRows, scrollHintPx * ScrollHintSlackRatio);
            double dev = Math.Abs(Dh - scrollHintPx);
            if (dev > slack)
                baseScore -= (dev - slack) * ScrollHintPenaltyPerPx;
            return baseScore;
        }
    }

    /// <summary>Thread-pool safe: stitches owned BGRA tiles into a pixel buffer (no WriteableBitmap).</summary>
    public static PixelStitchResult Stitch(IReadOnlyList<ScrollTilePixels> tiles)
        => StitchPixelsCore(tiles, 0, null, null);

    public static PixelStitchResult Stitch(
        IReadOnlyList<ScrollTilePixels> tiles,
        int estimatedScrollPxPerTile,
        IReadOnlyList<int>? perTileScrollPx = null)
        => StitchPixelsCore(tiles, estimatedScrollPxPerTile, perTileScrollPx, null);

    internal static PixelStitchResult Stitch(
        IReadOnlyList<ScrollTilePixels> tiles,
        IReadOnlyList<TileAlignment> precomputedAlignments)
        => StitchPixelsCore(tiles, 0, null, precomputedAlignments);

    /// <summary>
    /// Legacy UI-thread helper: copies WriteableBitmap tiles into pixel buffers, stitches off any thread
    /// affinity for Lock during compose is avoided by working on managed arrays.
    /// Prefer <see cref="Stitch(IReadOnlyList{ScrollTilePixels})"/>.
    /// </summary>
    public static StitchResult Stitch(IReadOnlyList<WriteableBitmap> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        var owned = new List<ScrollTilePixels>(tiles.Count);
        try
        {
            foreach (var wb in tiles)
            {
                owned.Add(CopyWriteableBitmapToTile(wb));
            }

            using var pixels = StitchPixelsCore(owned, 0, null, null);
            return new StitchResult
            {
                Bitmap = pixels.ToWriteableBitmap(),
                Offsets = pixels.Offsets,
                TotalHeight = pixels.TotalHeight,
            };
        }
        finally
        {
            foreach (var t in owned)
            {
                t.Dispose();
            }
        }
    }

    public static StitchResult Stitch(
        IReadOnlyList<WriteableBitmap> tiles,
        int estimatedScrollPxPerTile = 0,
        IReadOnlyList<int>? perTileScrollPx = null)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        var owned = new List<ScrollTilePixels>(tiles.Count);
        try
        {
            foreach (var wb in tiles)
            {
                owned.Add(CopyWriteableBitmapToTile(wb));
            }

            using var pixels = StitchPixelsCore(owned, estimatedScrollPxPerTile, perTileScrollPx, null);
            return new StitchResult
            {
                Bitmap = pixels.ToWriteableBitmap(),
                Offsets = pixels.Offsets,
                TotalHeight = pixels.TotalHeight,
            };
        }
        finally
        {
            foreach (var t in owned)
            {
                t.Dispose();
            }
        }
    }

    private static ScrollTilePixels CopyWriteableBitmapToTile(WriteableBitmap wb)
    {
        int w = wb.PixelWidth;
        int h = wb.PixelHeight;
        int stride = CaptureBuffers.BgraStride(w);
        int byteCount = CaptureBuffers.BgraByteCount(w, h);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount);
        wb.Lock();
        try
        {
            unsafe
            {
                int srcStride = wb.BackBufferStride;
                byte* src = (byte*)wb.BackBuffer;
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    new ReadOnlySpan<byte>(src + ((long)y * srcStride), rowBytes)
                        .CopyTo(buffer.AsSpan(y * stride, rowBytes));
                }
            }
        }
        finally
        {
            wb.Unlock();
        }

        return new ScrollTilePixels(buffer, w, h, stride, rentedFromPool: true);
    }

    /// <summary>
    /// Stitch layout without pixel composition: per-tile offsets, output
    /// size and truncation. Planning is thread-pool safe; the caller can
    /// then stream tile rows straight into the destination bitmap
    /// (<see cref="CopyTileRowsToWriteableBitmap"/>) and release each tile
    /// as it is consumed, instead of holding tiles + a full stitch buffer +
    /// the bitmap at once.
    /// </summary>
    internal sealed record StitchPlan(
        int Width,
        int TotalHeight,
        IReadOnlyList<StitchOffset> Offsets,
        bool Truncated);

    /// <summary>Plans a stitch from precomputed alignments (thread-pool safe).</summary>
    internal static StitchPlan PlanStitch(
        IReadOnlyList<ScrollTilePixels> tiles,
        IReadOnlyList<TileAlignment>? precomputedAlignments)
        => ComputeStitchPlan(tiles, 0, null, precomputedAlignments);

    /// <summary>
    /// Copies one tile's contributed rows into the destination bitmap.
    /// Must run on the bitmap's owning (UI STA) thread. Rows are written at
    /// the offset's DestY; contributing tiles cover the output contiguously.
    /// </summary>
    internal static unsafe void CopyTileRowsToWriteableBitmap(
        ScrollTilePixels tile,
        StitchOffset offset,
        WriteableBitmap dest)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ArgumentNullException.ThrowIfNull(offset);
        ArgumentNullException.ThrowIfNull(dest);
        if (offset.RowsContributed <= 0)
        {
            return;
        }

        // This copy is unsafe pointer arithmetic into the bitmap's back
        // buffer: a stale/mismatched plan (wrong tile, wrong destination,
        // out-of-range offset) must fail as an exception here instead of
        // writing outside the allocation.
        if (dest.Format != PixelFormats.Bgra32
            || tile.Width != dest.PixelWidth
            || offset.TopSkip < 0
            || offset.DestY < 0
            || (long)offset.TopSkip + offset.RowsContributed > tile.Height
            || (long)offset.DestY + offset.RowsContributed > dest.PixelHeight)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                "Stitch offset does not fit the tile/destination pair.");
        }

        var src = tile.DangerousGetArray();
        int srcStride = tile.Stride;
        int rowBytes = tile.Width * 4;
        dest.Lock();
        try
        {
            byte* dstBase = (byte*)dest.BackBuffer;
            int dstStride = dest.BackBufferStride;
            if (srcStride == dstStride)
            {
                fixed (byte* srcBase = src)
                {
                    Buffer.MemoryCopy(
                        srcBase + ((long)offset.TopSkip * srcStride),
                        dstBase + ((long)offset.DestY * dstStride),
                        (long)offset.RowsContributed * srcStride,
                        (long)offset.RowsContributed * srcStride);
                }
            }
            else
            {
                for (int row = 0; row < offset.RowsContributed; row++)
                {
                    int srcOffset = (offset.TopSkip + row) * srcStride;
                    long dstOffset = (long)(offset.DestY + row) * dstStride;
                    src.AsSpan(srcOffset, rowBytes)
                        .CopyTo(new Span<byte>(dstBase + dstOffset, rowBytes));
                }
            }

            dest.AddDirtyRect(new Int32Rect(0, offset.DestY, tile.Width, offset.RowsContributed));
        }
        finally
        {
            dest.Unlock();
        }
    }

    private static PixelStitchResult StitchPixelsCore(
        IReadOnlyList<ScrollTilePixels> tiles,
        int estimatedScrollPxPerTile,
        IReadOnlyList<int>? perTileScrollPx,
        IReadOnlyList<TileAlignment>? precomputedAlignments)
    {
        var plan = ComputeStitchPlan(tiles, estimatedScrollPxPerTile, perTileScrollPx, precomputedAlignments);
        return ComposeStitchedPixels(tiles, plan.Offsets.ToArray(), plan.Width, plan.TotalHeight, plan.Truncated);
    }

    private static StitchPlan ComputeStitchPlan(
        IReadOnlyList<ScrollTilePixels> tiles,
        int estimatedScrollPxPerTile,
        IReadOnlyList<int>? perTileScrollPx,
        IReadOnlyList<TileAlignment>? precomputedAlignments)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        if (tiles.Count == 0) throw new ArgumentException("At least one tile is required.", nameof(tiles));

        var first = tiles[0];
        int width = first.Width;
        int firstHeight = first.Height;
        if (width <= 0 || firstHeight <= 0)
            throw new ArgumentException("First tile has zero area.", nameof(tiles));
        ValidatePixelTiles(tiles, width);

        var offsets = new StitchOffset[tiles.Count];
        int maxHeight = ResolveMaxStitchedHeight(width);
        bool truncated = false;
        if (firstHeight > maxHeight)
        {
            firstHeight = maxHeight;
            truncated = true;
        }

        int totalHeight = firstHeight;
        int scrollHintPx = estimatedScrollPxPerTile;
        var recentDh = new List<int>(8);
        offsets[0] = new StitchOffset
        {
            TileIndex = 0,
            TopSkip = 0,
            RowsContributed = firstHeight,
            DestY = 0,
            Mode = "anchor",
        };
        int lastContributingIdx = 0;

        for (int i = 1; i < tiles.Count; i++)
        {
            var prev = tiles[i - 1];
            var cur = tiles[i];
            int curHeight = cur.Height;

            if (truncated)
            {
                offsets[i] = new StitchOffset
                {
                    TileIndex = i,
                    TopSkip = curHeight,
                    RowsContributed = 0,
                    DestY = totalHeight,
                    Mode = "height-cap",
                };
                continue;
            }

            if (perTileScrollPx != null && i - 1 < perTileScrollPx.Count && perTileScrollPx[i - 1] > 0)
                scrollHintPx = perTileScrollPx[i - 1];

            TileAlignment alignment = (precomputedAlignments != null && i - 1 < precomputedAlignments.Count)
                ? precomputedAlignments[i - 1]
                : AlignVerticalTilesPixelsWithFooter(prev, cur, scrollHintPx);

            // Cached alignments are trusted layout input to unsafe copies:
            // clamp them into the tile so a stale/corrupt alignment can
            // never produce a negative or over-long contribution (which
            // would read/write outside the tile and destination buffers).
            int topSkip = Math.Clamp(alignment.TopSkip, 0, curHeight);
            string mode = alignment.Mode;
            TileRelation relation = alignment.Relation;
            int stickyFooterRows = Math.Clamp(alignment.StickyBottomRows, 0, curHeight);

            if (relation == TileRelation.FullDuplicate)
            {
                offsets[i] = new StitchOffset
                {
                    TileIndex = i,
                    TopSkip = curHeight,
                    RowsContributed = 0,
                    DestY = totalHeight,
                    Mode = mode,
                };
                SnipVerbose.Scroll($"[stitch] tile {i}: full-duplicate — skipped");
                continue;
            }

            int rawShift = relation == TileRelation.NoOverlap ? curHeight : curHeight - topSkip;
            int effectiveTopSkip = relation == TileRelation.NoOverlap ? 0 : topSkip;

            // Trim static sticky-footer rows from the bottom of the previous contributing tile
            // so the footer only appears once at the bottom of the final stitched image.
            if (relation == TileRelation.PartialOverlap && stickyFooterRows > 0 && effectiveTopSkip >= stickyFooterRows)
            {
                var prevOff = offsets[lastContributingIdx];
                if (prevOff.RowsContributed > stickyFooterRows)
                {
                    offsets[lastContributingIdx] = new StitchOffset
                    {
                        TileIndex = prevOff.TileIndex,
                        TopSkip = prevOff.TopSkip,
                        RowsContributed = prevOff.RowsContributed - stickyFooterRows,
                        DestY = prevOff.DestY,
                        Mode = prevOff.Mode,
                    };
                    totalHeight -= stickyFooterRows;
                    effectiveTopSkip -= stickyFooterRows;
                }
            }

            int contributed = relation == TileRelation.NoOverlap ? curHeight : curHeight - effectiveTopSkip;
            if (totalHeight + contributed > maxHeight)
            {
                contributed = Math.Max(0, maxHeight - totalHeight);
                truncated = true;
                SnipVerbose.Scroll($"[stitch] tile {i}: height cap {maxHeight}px reached — truncating");
            }

            offsets[i] = new StitchOffset
            {
                TileIndex = i,
                TopSkip = effectiveTopSkip,
                RowsContributed = contributed,
                DestY = totalHeight,
                Mode = mode,
            };
            if (contributed > 0)
            {
                lastContributingIdx = i;
            }

            totalHeight += contributed;
            if (relation == TileRelation.PartialOverlap && rawShift >= MinHintContribPx)
            {
                recentDh.Add(rawShift);
                if (recentDh.Count > 6) recentDh.RemoveAt(0);
                scrollHintPx = Median(recentDh);
            }
            SnipVerbose.Scroll($"[stitch] tile {i}: {relation} skip={offsets[i].TopSkip} contrib={contributed} footer={stickyFooterRows} mode={mode} totalH={totalHeight} hint={scrollHintPx}");
        }

        return new StitchPlan(width, totalHeight, offsets, truncated);
    }

    private static unsafe PixelStitchResult ComposeStitchedPixels(
        IReadOnlyList<ScrollTilePixels> tiles, StitchOffset[] offsets, int width, int totalHeight, bool truncated)
    {
        int dstStride = CaptureBuffers.BgraStride(width);
        int byteCount = CaptureBuffers.BgraByteCount(width, totalHeight);
        var dest = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount);
        int pixelRowBytes = width * 4;

        // Contributing tiles write contiguous rows from y=0 (DestY advances
        // monotonically), so no pre-clear is needed. Same stride on both sides
        // lets each tile copy as one block instead of per-row spans.
        fixed (byte* dstBase = dest)
        {
            for (int i = 0; i < tiles.Count; i++)
            {
                var tile = tiles[i];
                var off = offsets[i];
                if (off.RowsContributed <= 0) continue;
                if (tile.Width != width
                    || off.TopSkip < 0
                    || off.DestY < 0
                    || (long)off.TopSkip + off.RowsContributed > tile.Height
                    || (long)off.DestY + off.RowsContributed > totalHeight)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(offsets),
                        "Stitch offset does not fit the tile/destination pair.");
                }
                var src = tile.DangerousGetArray();
                int srcStride = tile.Stride;
                int srcY = off.TopSkip;
                if (srcStride == dstStride)
                {
                    fixed (byte* srcBase = src)
                    {
                        Buffer.MemoryCopy(
                            srcBase + ((long)srcY * srcStride),
                            dstBase + ((long)off.DestY * dstStride),
                            (long)off.RowsContributed * srcStride,
                            (long)off.RowsContributed * srcStride);
                    }
                }
                else
                {
                    for (int row = 0; row < off.RowsContributed; row++)
                    {
                        int srcOffset = (srcY + row) * srcStride;
                        int dstOffset = (off.DestY + row) * dstStride;
                        src.AsSpan(srcOffset, pixelRowBytes).CopyTo(dest.AsSpan(dstOffset, pixelRowBytes));
                    }
                }
            }
        }

        return new PixelStitchResult
        {
            Pixels = dest,
            Width = width,
            Height = totalHeight,
            Stride = dstStride,
            Offsets = offsets,
            TotalHeight = totalHeight,
            Truncated = truncated,
            RentedFromPool = true,
        };
    }

    private static (int topSkip, string mode, TileRelation relation) AlignVerticalTilesPixels(
        ScrollTilePixels prev, ScrollTilePixels next, int scrollHintPx = 0)
    {
        var res = AlignVerticalTilesPixelsWithFooter(prev, next, scrollHintPx);
        return (res.TopSkip, res.Mode, res.Relation);
    }

    private static TileAlignment AlignVerticalTilesPixelsWithFooter(
        ScrollTilePixels prev, ScrollTilePixels next, int scrollHintPx = 0)
    {
        int width = prev.Width;
        int prevH = prev.Height;
        int nextH = next.Height;
        if (prevH <= 0 || nextH <= 0 || width <= 0)
            return new TileAlignment(0, "no-overlap", TileRelation.NoOverlap, 0);

        unsafe
        {
            fixed (byte* prevBase = prev.DangerousGetArray())
            fixed (byte* nextBase = next.DangerousGetArray())
            {
                return AlignVerticalTilesWithFooterFromPointers(
                    prevBase, prev.Stride, prevH,
                    nextBase, next.Stride, nextH,
                    width, scrollHintPx);
            }
        }
    }

    private static void ValidatePixelTiles(IReadOnlyList<ScrollTilePixels> tiles, int width)
    {
        for (int i = 1; i < tiles.Count; i++)
        {
            var t = tiles[i];
            if (t.Width != width)
                throw new ArgumentException(
                    $"Tile {i} has width {t.Width}, expected {width}.",
                    nameof(tiles));
            if (t.Height != tiles[i - 1].Height)
                throw new ArgumentException(
                    $"Tile {i} height {t.Height} differs from previous tile.",
                    nameof(tiles));
            if (t.Height <= 0)
                throw new ArgumentException($"Tile {i} has zero height.", nameof(tiles));
        }
    }

    private static int Median(IReadOnlyList<int> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[sorted.Length / 2];
    }
}
