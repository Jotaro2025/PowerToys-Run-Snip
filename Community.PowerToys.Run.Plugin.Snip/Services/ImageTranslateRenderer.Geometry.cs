// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

public static partial class ImageTranslateRenderer
{
    /// <summary>
    /// Returns true when <paramref name="line"/> has a usable 4-corner quad after clamping.
    /// </summary>
    internal static bool TryGetUsableQuad(
        OcrTextLine line,
        int imageWidth,
        int imageHeight,
        [NotNullWhen(true)] out Point[]? quad,
        out double localWidth,
        out double localHeight)
    {
        quad = null;
        localWidth = 0;
        localHeight = 0;
        if (line?.Corners == null || line.Corners.Count < 4)
        {
            return false;
        }

        var pts = new Point[4];
        for (int i = 0; i < 4; i++)
        {
            var p = line.Corners[i];
            if (double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y))
            {
                return false;
            }

            pts[i] = new Point(
                Math.Clamp(p.X, 0, imageWidth),
                Math.Clamp(p.Y, 0, imageHeight));
        }

        if (!IsUsableQuad(pts, out localWidth, out localHeight))
        {
            return false;
        }

        quad = pts;
        return true;
    }

    /// <summary>
    /// True when four corners form a non-degenerate quad (enough area / edge length).
    /// Assumes order TL → TR → BR → BL.
    /// </summary>
    internal static bool IsUsableQuad(IReadOnlyList<Point>? corners, out double localWidth, out double localHeight)
    {
        localWidth = 0;
        localHeight = 0;
        if (corners == null || corners.Count < 4)
        {
            return false;
        }

        double area = Math.Abs(Shoelace(corners));
        if (area < MinQuadArea)
        {
            return false;
        }

        localWidth = Distance(corners[0], corners[1]);
        localHeight = Distance(corners[0], corners[3]);
        if (localWidth < MinEdgeLength || localHeight < MinEdgeLength)
        {
            // Try the other pair of adjacent edges (TR→BR, TL→BL already tried height).
            double w2 = Distance(corners[3], corners[2]);
            double h2 = Distance(corners[1], corners[2]);
            localWidth = Math.Max(localWidth, w2);
            localHeight = Math.Max(localHeight, h2);
        }

        return localWidth >= MinEdgeLength && localHeight >= MinEdgeLength;
    }

    /// <summary>
    /// True when <paramref name="corners"/> represents a genuinely rotated or vertical
    /// quad (slope &gt; ~2.5° or tall narrow box). Axis-aligned horizontal PaddleOCR
    /// quads return false so they benefit from paragraph grouping, ink expansion, and
    /// box growth.
    /// </summary>
    internal static bool IsRotatedQuad(IReadOnlyList<Point>? corners)
    {
        if (!IsUsableQuad(corners, out double w, out double h))
        {
            return false;
        }

        if (w < h * 0.65)
        {
            return true;
        }

        const double sinThreshold = 0.044;
        double dyTop = Math.Abs(corners![1].Y - corners[0].Y);
        double dxLeft = Math.Abs(corners[3].X - corners[0].X);
        return (dyTop / Math.Max(1.0, w)) > sinThreshold
            || (dxLeft / Math.Max(1.0, h)) > sinThreshold;
    }

    /// <summary>
    /// Affine matrix mapping local rectangle (0,0)-(w,h) onto quad corners TL/TR/BL
    /// (indices 0, 1, 3). BR is not independently constrained (affine).
    /// </summary>
    internal static Matrix CreateAffineFromQuad(IReadOnlyList<Point> quad, double localWidth, double localHeight)
    {
        ArgumentNullException.ThrowIfNull(quad);
        if (quad.Count < 4)
        {
            throw new ArgumentException("Quad needs 4 corners.", nameof(quad));
        }

        if (localWidth < MinEdgeLength || localHeight < MinEdgeLength)
        {
            throw new ArgumentException("Local size is degenerate.");
        }

        Point tl = quad[0];
        Point tr = quad[1];
        Point bl = quad[3];

        // (0,0)->TL, (w,0)->TR, (0,h)->BL
        double a = (tr.X - tl.X) / localWidth;
        double d = (tr.Y - tl.Y) / localWidth;
        double b = (bl.X - tl.X) / localHeight;
        double e = (bl.Y - tl.Y) / localHeight;
        double c = tl.X;
        double f = tl.Y;
        return new Matrix(a, d, b, e, c, f);
    }

    private static double Shoelace(IReadOnlyList<Point> pts)
    {
        double sum = 0;
        for (int i = 0; i < 4; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % 4];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2.0;
    }

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static Rect BoundsOf(IReadOnlyList<Point> pts)
    {
        double minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
        for (int i = 1; i < pts.Count; i++)
        {
            minX = Math.Min(minX, pts[i].X);
            maxX = Math.Max(maxX, pts[i].X);
            minY = Math.Min(minY, pts[i].Y);
            maxY = Math.Max(maxY, pts[i].Y);
        }

        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>Clamps a box to image bounds.</summary>
    internal static Rect Clamp(Rect box, int width, int height)
    {
        double x = Math.Clamp(box.X, 0, width);
        double y = Math.Clamp(box.Y, 0, height);
        double r = Math.Clamp(box.Right, 0, width);
        double b = Math.Clamp(box.Bottom, 0, height);
        return new Rect(x, y, Math.Max(0, r - x), Math.Max(0, b - y));
    }

    /// <summary>Expands a box outward then clamps to the image.</summary>
    internal static Rect ExpandBox(Rect box, double expandX, double expandY, int width, int height)
    {
        var expanded = new Rect(
            box.X - expandX,
            box.Y - expandY,
            box.Width + (expandX * 2),
            box.Height + (expandY * 2));
        return Clamp(expanded, width, height);
    }

    /// <summary>
    /// Collects background samples on rings around <paramref name="box"/> (positions
    /// plus colors, for both the median and the plane fit).
    /// </summary>
    internal static void CollectRingSamples(
        ReadOnlySpan<byte> pixels,
        int stride,
        int width,
        int height,
        Rect box,
        List<BackgroundSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        int left = (int)Math.Floor(box.X);
        int top = (int)Math.Floor(box.Y);
        int right = (int)Math.Ceiling(box.Right);
        int bottom = (int)Math.Ceiling(box.Bottom);
        int boxW = Math.Max(1, right - left);
        int boxH = Math.Max(1, bottom - top);
        int stepX = Math.Max(1, boxW / 6);
        int stepY = Math.Max(1, boxH / 6);

        foreach (int ring in SampleRingOffsets)
        {
            for (int x = left; x <= right; x += stepX)
            {
                AddBackgroundSample(pixels, samples, stride, width, height, x, top - ring);
                AddBackgroundSample(pixels, samples, stride, width, height, x, bottom + ring - 1);
            }

            for (int y = top; y <= bottom; y += stepY)
            {
                AddBackgroundSample(pixels, samples, stride, width, height, left - ring, y);
                AddBackgroundSample(pixels, samples, stride, width, height, right + ring - 1, y);
            }

            AddBackgroundSample(pixels, samples, stride, width, height, left - ring, top - ring);
            AddBackgroundSample(pixels, samples, stride, width, height, right + ring - 1, top - ring);
            AddBackgroundSample(pixels, samples, stride, width, height, left - ring, bottom + ring - 1);
            AddBackgroundSample(pixels, samples, stride, width, height, right + ring - 1, bottom + ring - 1);
        }
    }

    /// <summary>
    /// Multi-ring samples around <paramref name="box"/> and returns the per-channel median.
    /// Avoids the muddy average of mixed edge pixels on complex backgrounds.
    /// </summary>
    internal static Color SampleBackground(ReadOnlySpan<byte> pixels, int stride, int width, int height, Rect box)
    {
        var ring = new List<BackgroundSample>(64);
        CollectRingSamples(pixels, stride, width, height, box, ring);

        var samples = new List<(byte R, byte G, byte B)>(ring.Count + 5);
        foreach (var sample in ring)
        {
            samples.Add((sample.R, sample.G, sample.B));
        }

        if (samples.Count == 0)
        {
            int left = (int)Math.Floor(box.X);
            int top = (int)Math.Floor(box.Y);
            int right = (int)Math.Ceiling(box.Right);
            int bottom = (int)Math.Ceiling(box.Bottom);
            TryAppendSample(pixels, samples, stride, width, height, left + 1, top + 1);
            TryAppendSample(pixels, samples, stride, width, height, right - 2, top + 1);
            TryAppendSample(pixels, samples, stride, width, height, left + 1, bottom - 2);
            TryAppendSample(pixels, samples, stride, width, height, right - 2, bottom - 2);
            TryAppendSample(pixels, samples, stride, width, height, (left + right) / 2, (top + bottom) / 2);
        }

        if (samples.Count == 0)
        {
            return Colors.White;
        }

        return MedianColor(samples);
    }

    private static void AddBackgroundSample(
        ReadOnlySpan<byte> pixels,
        List<BackgroundSample> samples,
        int stride,
        int width,
        int height,
        int px,
        int py)
    {
        if (px < 0 || py < 0 || px >= width || py >= height)
        {
            return;
        }

        int i = (py * stride) + (px * 4);
        samples.Add(new BackgroundSample(px, py, pixels[i + 2], pixels[i + 1], pixels[i]));
    }

    private static void TryAppendSample(
        ReadOnlySpan<byte> pixels,
        List<(byte R, byte G, byte B)> samples,
        int stride,
        int width,
        int height,
        int px,
        int py)
    {
        if (px < 0 || py < 0 || px >= width || py >= height)
        {
            return;
        }

        int i = (py * stride) + (px * 4);
        samples.Add((pixels[i + 2], pixels[i + 1], pixels[i]));
    }

    /// <summary>Per-channel median of RGB samples.</summary>
    internal static Color MedianColor(IReadOnlyList<(byte R, byte G, byte B)> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        int n = samples.Count;
        if (n == 0)
        {
            return Colors.White;
        }

        // Single-pass fill + Span.Sort — avoids 3× Select().ToArray() on the hot sample path.
        // Cap stackalloc so huge caller-built lists fall back to heap without blowing the stack.
        const int stackCap = 512;
        Span<byte> rs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        Span<byte> gs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        Span<byte> bs = n <= stackCap ? stackalloc byte[n] : new byte[n];
        for (int i = 0; i < n; i++)
        {
            var s = samples[i];
            rs[i] = s.R;
            gs[i] = s.G;
            bs[i] = s.B;
        }

        rs.Sort();
        gs.Sort();
        bs.Sort();
        int mid = n / 2;
        if ((n % 2) == 0)
        {
            return Color.FromRgb(
                (byte)((rs[mid - 1] + rs[mid]) / 2),
                (byte)((gs[mid - 1] + gs[mid]) / 2),
                (byte)((bs[mid - 1] + bs[mid]) / 2));
        }

        return Color.FromRgb(rs[mid], gs[mid], bs[mid]);
    }

    internal static Color ContrastingText(Color bg)
    {
        double luminance = ((0.2126 * bg.R) + (0.7152 * bg.G) + (0.0722 * bg.B)) / 255.0;
        return luminance > 0.55 ? Colors.Black : Colors.White;
    }
}
