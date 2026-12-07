// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

public static partial class ImageTranslateRenderer
{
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
