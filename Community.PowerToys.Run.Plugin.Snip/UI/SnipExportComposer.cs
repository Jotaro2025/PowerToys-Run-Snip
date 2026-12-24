// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Composites the export bitmap for a selection: the physical-pixel crop,
/// plus annotations rendered on top via <see cref="RenderTargetBitmap"/>
/// only when markup exists (no markup → no RTB pass, which copy/save/OCR
/// skip). The result is always materialized once into a frozen,
/// selection-sized bitmap: returning the lazy <see cref="CroppedBitmap"/>
/// chain would make every downstream consumer (beautify, PNG encode,
/// clipboard) deep-clone the whole source — up to the entire virtual
/// desktop — on the UI thread to get a frozen snapshot. PNG encoding runs
/// on the thread pool (<see cref="PngEncoder.EncodeAsync"/>).
/// </summary>
internal static class SnipExportComposer
{
    /// <summary>
    /// Builds the selection bitmap. Must run on the UI thread: the source bitmap
    /// and the annotation canvas are Dispatcher-affine.
    /// </summary>
    /// <param name="source">Full-resolution source (physical pixels, UI-thread owned).</param>
    /// <param name="annotations">Markup canvas whose items render on top of the crop.</param>
    /// <param name="selection">Selection in logical (DIP) coordinates.</param>
    /// <param name="dpiScale">DIP→source-pixel scale of the overlay.</param>
    /// <param name="sourceOriginDip">
    /// Overlay DIP position of the source bitmap's top-left corner. Zero for a
    /// screen capture (source covers the overlay); the centered image rect's
    /// origin when editing an existing image. Annotations stay in overlay DIP
    /// coordinates either way — only the crop window shifts.
    /// </param>
    public static BitmapSource BuildResultBitmap(
        BitmapSource source,
        AnnotationCanvas annotations,
        Rect selection,
        double dpiScale,
        Point sourceOriginDip = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(annotations);

        // Selection is in logical (DIP) coords; the source bitmap is physical pixels.
        double dpi = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;

        // Clamp the crop origin into the source as well as its size: a
        // selection starting past the source edge (image-edit origin
        // shift, rounding) otherwise produced a 1px crop rectangle
        // outside the bitmap and CroppedBitmap threw.
        int x = Math.Clamp(
            (int)Math.Round((selection.X - sourceOriginDip.X) * dpi),
            0,
            Math.Max(0, source.PixelWidth - 1));
        int y = Math.Clamp(
            (int)Math.Round((selection.Y - sourceOriginDip.Y) * dpi),
            0,
            Math.Max(0, source.PixelHeight - 1));
        int w = (int)Math.Round(selection.Width * dpi);
        int h = (int)Math.Round(selection.Height * dpi);
        w = Math.Max(1, Math.Min(w, source.PixelWidth - x));
        h = Math.Max(1, Math.Min(h, source.PixelHeight - y));

        // 1) Crop the source 1:1.
        var cropped = new CroppedBitmap(source, new Int32Rect(x, y, w, h));

        // No markup → skip RenderTargetBitmap, but still materialize the
        // selection once into a frozen standalone bitmap (selection-sized
        // copy here) so beautify/PNG/clipboard reuse it instead of each
        // cloning the full source chain. MaterializeFrozen never freezes
        // the live source.
        if (annotations.Items.Count == 0)
        {
            return BitmapPreview.MaterializeFrozen(cropped);
        }

        // 2) Render annotations on top of the 1:1 crop. AnnotationCanvas only
        //    draws markup (not the background); mosaic still samples its SourceBitmap
        //    at the corresponding source pixels.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(cropped, new Rect(0, 0, w, h));
            var matrix = new Matrix(dpi, 0, 0, dpi, -selection.X * dpi, -selection.Y * dpi);
            dc.PushTransform(new MatrixTransform(matrix));
            annotations.RenderAnnotations(dc);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        // Standalone bitmap: freezing it cannot cascade into the live source,
        // and downstream consumers then skip their snapshot clone entirely.
        if (rtb.CanFreeze)
        {
            rtb.Freeze();
        }

        return rtb;
    }
}
