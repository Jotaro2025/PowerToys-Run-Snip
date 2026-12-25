// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Pure bitmap and annotation geometry transforms for 90-degree rotations
/// and horizontal/vertical flips inside the screenshot editor.
/// </summary>
public static class BitmapTransformHelper
{
    /// <summary>
    /// Returns a new <see cref="WriteableBitmap"/> containing <paramref name="source"/>
    /// rotated or flipped according to <paramref name="kind"/>.
    /// </summary>
    public static WriteableBitmap TransformBitmap(BitmapSource source, ImageTransformKind kind)
    {
        ArgumentNullException.ThrowIfNull(source);

        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int srcStride = checked(w * 4);
        byte[] srcPixels = new byte[checked(srcStride * h)];
        bgra.CopyPixels(srcPixels, srcStride, 0);

        bool swapAxes = kind is ImageTransformKind.RotateClockwise or ImageTransformKind.RotateCounterClockwise;
        int outW = swapAxes ? h : w;
        int outH = swapAxes ? w : h;
        int dstStride = checked(outW * 4);
        byte[] dstPixels = new byte[checked(dstStride * outH)];

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * srcStride;
            for (int x = 0; x < w; x++)
            {
                int srcIdx = srcRow + (x * 4);
                int dstX;
                int dstY;
                switch (kind)
                {
                    case ImageTransformKind.RotateClockwise:
                        dstX = h - 1 - y;
                        dstY = x;
                        break;
                    case ImageTransformKind.RotateCounterClockwise:
                        dstX = y;
                        dstY = w - 1 - x;
                        break;
                    case ImageTransformKind.FlipHorizontal:
                        dstX = w - 1 - x;
                        dstY = y;
                        break;
                    case ImageTransformKind.FlipVertical:
                        dstX = x;
                        dstY = h - 1 - y;
                        break;
                    default:
                        dstX = x;
                        dstY = y;
                        break;
                }

                int dstIdx = (dstY * dstStride) + (dstX * 4);
                dstPixels[dstIdx] = srcPixels[srcIdx];
                dstPixels[dstIdx + 1] = srcPixels[srcIdx + 1];
                dstPixels[dstIdx + 2] = srcPixels[srcIdx + 2];
                dstPixels[dstIdx + 3] = srcPixels[srcIdx + 3];
            }
        }

        var result = new WriteableBitmap(outW, outH, bgra.DpiX > 0 ? bgra.DpiX : 96, bgra.DpiY > 0 ? bgra.DpiY : 96, PixelFormats.Bgra32, null);
        result.WritePixels(new Int32Rect(0, 0, outW, outH), dstPixels, dstStride, 0);
        return result;
    }

    /// <summary>
    /// Maps a point from <paramref name="oldBounds"/> into <paramref name="newBounds"/>
    /// under <paramref name="kind"/> using normalized coordinates so both aspect-ratio
    /// swaps and viewport refitting stay exact.
    /// </summary>
    public static Point TransformPoint(Point pt, Rect oldBounds, Rect newBounds, ImageTransformKind kind)
    {
        double u = oldBounds.Width > 0 ? (pt.X - oldBounds.X) / oldBounds.Width : 0;
        double v = oldBounds.Height > 0 ? (pt.Y - oldBounds.Y) / oldBounds.Height : 0;

        (double nu, double nv) = kind switch
        {
            ImageTransformKind.RotateClockwise => (1.0 - v, u),
            ImageTransformKind.RotateCounterClockwise => (v, 1.0 - u),
            ImageTransformKind.FlipHorizontal => (1.0 - u, v),
            ImageTransformKind.FlipVertical => (u, 1.0 - v),
            _ => (u, v),
        };

        return new Point(newBounds.X + (nu * newBounds.Width), newBounds.Y + (nv * newBounds.Height));
    }

    /// <summary>Transforms and normalizes a rectangle from <paramref name="oldBounds"/> into <paramref name="newBounds"/>.</summary>
    public static Rect TransformRect(Rect rect, Rect oldBounds, Rect newBounds, ImageTransformKind kind)
    {
        Point p1 = TransformPoint(rect.TopLeft, oldBounds, newBounds, kind);
        Point p2 = TransformPoint(rect.BottomRight, oldBounds, newBounds, kind);
        return new Rect(
            Math.Min(p1.X, p2.X),
            Math.Min(p1.Y, p2.Y),
            Math.Abs(p2.X - p1.X),
            Math.Abs(p2.Y - p1.Y));
    }

    /// <summary>
    /// Transforms any annotation from <paramref name="oldBounds"/> into <paramref name="newBounds"/>,
    /// scaling size attributes by <paramref name="scaleRatio"/>.
    /// </summary>
    public static Annotation TransformAnnotation(
        Annotation a,
        Rect oldBounds,
        Rect newBounds,
        double scaleRatio,
        ImageTransformKind kind)
    {
        ArgumentNullException.ThrowIfNull(a);
        double scale = double.IsFinite(scaleRatio) && scaleRatio > 0 ? scaleRatio : 1.0;

        return a switch
        {
            RectAnnotation r => r with
            {
                Rect = TransformRect(r.Rect, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, r.StrokeWidth * scale),
            },
            EllipseAnnotation e => e with
            {
                Rect = TransformRect(e.Rect, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, e.StrokeWidth * scale),
            },
            HighlightAnnotation h => h with
            {
                Rect = TransformRect(h.Rect, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, h.StrokeWidth * scale),
            },
            MosaicAnnotation m => m with
            {
                Rect = TransformRect(m.Rect, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, m.StrokeWidth * scale),
                BlockSize = Math.Clamp((int)Math.Round(m.BlockSize * scale), 4, 48),
            },
            ArrowAnnotation arr => arr with
            {
                Start = TransformPoint(arr.Start, oldBounds, newBounds, kind),
                End = TransformPoint(arr.End, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, arr.StrokeWidth * scale),
            },
            LineAnnotation line => line with
            {
                Start = TransformPoint(line.Start, oldBounds, newBounds, kind),
                End = TransformPoint(line.End, oldBounds, newBounds, kind),
                StrokeWidth = Math.Max(1.0, line.StrokeWidth * scale),
            },
            PenAnnotation pen => pen with
            {
                Points = pen.Points.Select(p => TransformPoint(p, oldBounds, newBounds, kind)).ToArray(),
                StrokeWidth = Math.Max(1.0, pen.StrokeWidth * scale),
            },
            StepAnnotation step => step with
            {
                Center = TransformPoint(step.Center, oldBounds, newBounds, kind),
                Radius = Math.Max(8.0, step.Radius * scale),
                StrokeWidth = Math.Max(1.0, step.StrokeWidth * scale),
            },
            TextAnnotation text => text with
            {
                Origin = TransformPoint(text.Origin, oldBounds, newBounds, kind),
                FontSize = TextFontSizes.Clamp(text.FontSize * scale),
            },
            _ => a,
        };
    }

    /// <summary>
    /// Remaps an annotation linearly from <paramref name="oldBounds"/> to <paramref name="newBounds"/>
    /// without rotating or flipping (used when promoting a live capture crop into centered image-edit mode).
    /// </summary>
    public static Annotation RemapAnnotation(Annotation a, Rect oldBounds, Rect newBounds)
    {
        ArgumentNullException.ThrowIfNull(a);
        double scaleX = oldBounds.Width > 0 ? newBounds.Width / oldBounds.Width : 1.0;
        double scaleY = oldBounds.Height > 0 ? newBounds.Height / oldBounds.Height : 1.0;
        double scale = Math.Min(scaleX, scaleY);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1.0;
        }

        Point Map(Point p) => new(
            newBounds.X + ((p.X - oldBounds.X) * scaleX),
            newBounds.Y + ((p.Y - oldBounds.Y) * scaleY));

        Rect MapRect(Rect r)
        {
            Point tl = Map(r.TopLeft);
            Point br = Map(r.BottomRight);
            return new Rect(Math.Min(tl.X, br.X), Math.Min(tl.Y, br.Y), Math.Abs(br.X - tl.X), Math.Abs(br.Y - tl.Y));
        }

        return a switch
        {
            RectAnnotation r => r with { Rect = MapRect(r.Rect), StrokeWidth = Math.Max(1.0, r.StrokeWidth * scale) },
            EllipseAnnotation e => e with { Rect = MapRect(e.Rect), StrokeWidth = Math.Max(1.0, e.StrokeWidth * scale) },
            HighlightAnnotation h => h with { Rect = MapRect(h.Rect), StrokeWidth = Math.Max(1.0, h.StrokeWidth * scale) },
            MosaicAnnotation m => m with
            {
                Rect = MapRect(m.Rect),
                StrokeWidth = Math.Max(1.0, m.StrokeWidth * scale),
                BlockSize = Math.Clamp((int)Math.Round(m.BlockSize * scale), 4, 48),
            },
            ArrowAnnotation arr => arr with { Start = Map(arr.Start), End = Map(arr.End), StrokeWidth = Math.Max(1.0, arr.StrokeWidth * scale) },
            LineAnnotation line => line with { Start = Map(line.Start), End = Map(line.End), StrokeWidth = Math.Max(1.0, line.StrokeWidth * scale) },
            PenAnnotation pen => pen with { Points = pen.Points.Select(Map).ToArray(), StrokeWidth = Math.Max(1.0, pen.StrokeWidth * scale) },
            StepAnnotation step => step with { Center = Map(step.Center), Radius = Math.Max(8.0, step.Radius * scale), StrokeWidth = Math.Max(1.0, step.StrokeWidth * scale) },
            TextAnnotation text => text with { Origin = Map(text.Origin), FontSize = TextFontSizes.Clamp(text.FontSize * scale) },
            _ => a,
        };
    }
}
