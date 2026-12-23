// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class AnnotationCanvas
{
    private bool ShouldPreviewMosaic(MosaicAnnotation m)
    {
        if (ReferenceEquals(m, _livePreview))
        {
            return true;
        }

        // Select-tool move/resize of a committed mosaic while the mouse is down.
        if (_dragging
            && ActiveTool == ToolIds.Select
            && SelectedIndex is int idx
            && idx >= 0
            && idx < Items.Count
            && ReferenceEquals(Items[idx], m))
        {
            return true;
        }

        return false;
    }

    private void InvalidateMosaicPreview()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastMosaicInvalidateUtc).TotalMilliseconds < MosaicInvalidateMinMs)
        {
            return;
        }

        _lastMosaicInvalidateUtc = now;
        InvalidateVisual();
    }

    private bool IsMosaicDragInteraction()
    {
        if (ActiveTool == ToolIds.Mosaic)
        {
            return true;
        }

        return ActiveTool == ToolIds.Select
            && SelectedIndex is int idx
            && idx >= 0
            && idx < Items.Count
            && Items[idx] is MosaicAnnotation;
    }

    private void DrawMosaic(DrawingContext dc, MosaicAnnotation m, bool preview)
    {
        var src = SourceBitmap;
        if (src == null)
        {
            return;
        }

        int sw = src.PixelWidth;
        int sh = src.PixelHeight;
        var origin = SourceOffset;
        double scale = SourceDpiScale;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        var rect = m.Rect;
        int x0 = Math.Max(0, (int)Math.Floor((rect.X + origin.X) * scale));
        int y0 = Math.Max(0, (int)Math.Floor((rect.Y + origin.Y) * scale));
        int x1 = Math.Min(sw, (int)Math.Ceiling((rect.Right + origin.X) * scale));
        int y1 = Math.Min(sh, (int)Math.Ceiling((rect.Bottom + origin.Y) * scale));
        int regionW = x1 - x0;
        int regionH = y1 - y0;
        if (regionW <= 0 || regionH <= 0)
        {
            return;
        }

        var dest = new Rect(
            (x0 / scale) - origin.X,
            (y0 / scale) - origin.Y,
            regionW / scale,
            regionH / scale);
        if (m.Effect == MosaicEffectKind.SolidRedact)
        {
            dc.DrawRectangle(GetFrozenBrush(m.Stroke), null, dest);
            return;
        }

        int bs = Math.Max(4, (int)Math.Round(m.BlockSize * scale));
        var mode = preview
            ? MosaicBlocks.SampleMode.Preview2x2
            : MosaicBlocks.SampleMode.FullAverage;

        // Committed mosaics are immutable: cache the rendered region and skip the
        // pixel work on every later render pass. Drag previews stay on the shared
        // scratch overlay because their rect shrinks/grows continuously. The
        // source bitmap/origin/block size are part of the key: scroll capture
        // can swap SourceBitmap under the same annotation instance.
        StrongBox<CachedMosaic>? box = null;
        if (!preview && _mosaicCache.TryGetValue(m, out box))
        {
            var cached = box.Value;
            if (ReferenceEquals(cached.Source, src)
                && cached.OriginX == x0
                && cached.OriginY == y0
                && cached.BlockSize == bs
                && cached.Effect == m.Effect
                && cached.Bitmap.PixelWidth == regionW
                && cached.Bitmap.PixelHeight == regionH)
            {
                dc.DrawImage(cached.Bitmap, dest);
                return;
            }
        }

        // Drag preview renders downsampled (≤1 MP, compositor upscales) so a
        // full-screen mosaic/blur does not recompute every pixel per frame;
        // committed/export rendering below stays full-resolution.
        int previewFactor = preview ? MosaicBlocks.ComputePreviewFactor(regionW, regionH) : 1;
        int targetW = MosaicBlocks.PreviewDimension(regionW, previewFactor);
        int targetH = MosaicBlocks.PreviewDimension(regionH, previewFactor);

        WriteableBitmap target;
        if (preview)
        {
            EnsureMosaicOverlay(targetW, targetH);
            target = _mosaicOverlay!;
        }
        else
        {
            WriteableBitmap? existingTarget = box?.Value.Bitmap;
            if (existingTarget == null
                || existingTarget.PixelWidth != regionW
                || existingTarget.PixelHeight != regionH
                || existingTarget.Format != PixelFormats.Bgra32)
            {
                target = new WriteableBitmap(regionW, regionH, 96, 96, PixelFormats.Bgra32, null);
            }
            else
            {
                target = existingTarget;
            }
        }

        target.Lock();
        src.Lock();
        try
        {
            unsafe
            {
                if (m.Effect == MosaicEffectKind.GaussianBlur)
                {
                    int radius = preview ? Math.Max(2, bs / 2) : Math.Max(3, bs);
                    if (preview)
                    {
                        MosaicBlocks.FillGaussianBlurPreviewDownsampled(
                            (byte*)src.BackBuffer,
                            src.BackBufferStride,
                            sw,
                            sh,
                            (byte*)target.BackBuffer,
                            target.BackBufferStride,
                            x0,
                            y0,
                            x1,
                            y1,
                            radius,
                            previewFactor);
                    }
                    else
                    {
                        MosaicBlocks.FillGaussianBlur(
                            (byte*)src.BackBuffer,
                            src.BackBufferStride,
                            sw,
                            sh,
                            (byte*)target.BackBuffer,
                            target.BackBufferStride,
                            x0,
                            y0,
                            x1,
                            y1,
                            radius);
                    }
                }
                else if (preview)
                {
                    MosaicBlocks.FillPreviewDownsampled(
                        (byte*)src.BackBuffer,
                        src.BackBufferStride,
                        sw,
                        sh,
                        (byte*)target.BackBuffer,
                        target.BackBufferStride,
                        x0,
                        y0,
                        x1,
                        y1,
                        bs,
                        previewFactor);
                }
                else
                {
                    MosaicBlocks.Fill(
                        (byte*)src.BackBuffer,
                        src.BackBufferStride,
                        sw,
                        sh,
                        (byte*)target.BackBuffer,
                        target.BackBufferStride,
                        x0,
                        y0,
                        x1,
                        y1,
                        bs,
                        mode);
                }
            }

            target.AddDirtyRect(new Int32Rect(0, 0, targetW, targetH));
        }
        finally
        {
            src.Unlock();
            target.Unlock();
        }

        if (preview)
        {
            // Draw only the used sub-rect when the scratch bitmap is larger;
            // the downsampled preview is upscaled into the region rect.
            var crop = new CroppedBitmap(_mosaicOverlay, new Int32Rect(0, 0, targetW, targetH));
            dc.DrawImage(crop, dest);
        }
        else
        {
            // Publish only after the pixels are filled, so a failed fill
            // cannot leave a blank bitmap cached as a valid render.
            var entry = new CachedMosaic(src, x0, y0, bs, m.Effect, target);
            if (box == null)
            {
                _mosaicCache.Add(m, new StrongBox<CachedMosaic>(entry));
            }
            else
            {
                box.Value = entry;
            }

            dc.DrawImage(target, dest);
        }
    }

    private void EnsureMosaicOverlay(int width, int height)
    {
        if (_mosaicOverlay != null
            && _mosaicOverlay.PixelWidth >= width
            && _mosaicOverlay.PixelHeight >= height
            && _mosaicOverlay.Format == PixelFormats.Bgra32
            && (long)_mosaicOverlay.PixelWidth * _mosaicOverlay.PixelHeight
                <= 4L * width * height)
        {
            return;
        }

        // Oversized scratch (a previous huge preview) is released instead of
        // staying resident for the whole session; the 4x hysteresis avoids
        // reallocating on every drag-resize oscillation.

        // Grow with a little slack so drag resize reallocates less often,
        // unless the old scratch is oversized for this preview (shrink to
        // exact instead of keeping the huge buffer).
        bool oversized = _mosaicOverlay != null
            && (long)_mosaicOverlay.PixelWidth * _mosaicOverlay.PixelHeight
                > 4L * width * height;
        int allocW = oversized ? width : Math.Max(width, _mosaicOverlay?.PixelWidth ?? 0);
        int allocH = oversized ? height : Math.Max(height, _mosaicOverlay?.PixelHeight ?? 0);
        _mosaicOverlay = new WriteableBitmap(allocW, allocH, 96, 96, PixelFormats.Bgra32, null);
    }

    /// <summary>Maps toolbar stroke width to mosaic tile size (thicker = coarser).</summary>
    private static int MosaicBlockSizeFromStroke(double strokeWidth)
        => Math.Clamp((int)Math.Round(strokeWidth * 4), 4, 48);
}
