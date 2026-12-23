// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Pure layout math for editing an existing image (clipboard / file / history)
/// in the fullscreen snip overlay: the image is centered on the monitor,
/// shown at most 1:1 with physical pixels (never upscaled), and shrunk to fit
/// when larger than the viewport. The editor selection starts as the whole
/// image rect, so confirm/copy/save/OCR/translate/pin operate on the full
/// original resolution even when the preview is scaled down. For extreme
/// aspect ratios the short display edge may be below 1 DIP; it is never
/// clamped per-axis, because both axes share one source-pixels-per-DIP
/// scale and a clamp would silently crop the long axis on export.
/// </summary>
public static class ImageEditLayout
{
    /// <summary>Horizontal breathing room kept around the image, in DIPs.</summary>
    public const double SideMarginDip = 48;

    /// <summary>Space kept above the image, in DIPs.</summary>
    public const double TopMarginDip = 32;

    /// <summary>
    /// Space kept below the image so the annotation toolbar can sit under the
    /// selection instead of covering the image, in DIPs.
    /// </summary>
    public const double BottomReserveDip = 88;

    /// <summary>
    /// Computes where <paramref name="imagePixelWidth"/>×<paramref name="imagePixelHeight"/>
    /// is displayed inside a <paramref name="viewportDipWidth"/>×<paramref name="viewportDipHeight"/>
    /// overlay whose window DPI scale is <paramref name="windowDpiScale"/>
    /// (physical pixels per DIP, e.g. 1.5 at 150% scaling).
    /// </summary>
    /// <returns>
    /// The image rect in overlay DIPs and the source-pixels-per-DIP scale the
    /// editor must use to map selection DIPs back to original image pixels.
    /// </returns>
    public static (Rect ImageRectDip, double SourcePixelsPerDip) Compute(
        int imagePixelWidth,
        int imagePixelHeight,
        double viewportDipWidth,
        double viewportDipHeight,
        double windowDpiScale)
    {
        if (imagePixelWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(imagePixelWidth));
        }

        if (imagePixelHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(imagePixelHeight));
        }

        double dpi = double.IsFinite(windowDpiScale) && windowDpiScale > 0 ? windowDpiScale : 1.0;
        double viewportW = double.IsFinite(viewportDipWidth) ? Math.Max(1, viewportDipWidth) : 1;
        double viewportH = double.IsFinite(viewportDipHeight) ? Math.Max(1, viewportDipHeight) : 1;

        // Natural size: one image pixel per physical screen pixel.
        double naturalW = imagePixelWidth / dpi;
        double naturalH = imagePixelHeight / dpi;

        double availableW = Math.Max(1, viewportW - (2 * SideMarginDip));
        double availableH = Math.Max(1, viewportH - TopMarginDip - BottomReserveDip);

        // Shrink to fit, never upscale past 1:1 physical pixels.
        double fit = Math.Min(1.0, Math.Min(availableW / naturalW, availableH / naturalH));

        // Do NOT clamp either display edge up to 1 DIP independently. The
        // editor maps both axes through the single SourcePixelsPerDip scale,
        // so an extreme aspect ratio (e.g. 30x32767, whose fitted width is
        // ~0.88 DIP) would decouple the axes: clamping the width to 1 DIP
        // makes the scale 30 px/DIP, and the 960-DIP height then exports
        // only 28800 of the 32767 source rows. A sub-DIP short edge is
        // barely visible, but the initial full-image selection (and every
        // annotation / crop mapping) stays exact on both axes.
        double displayW = naturalW * fit;
        double displayH = naturalH * fit;

        double x = Math.Max(0, (viewportW - displayW) / 2);
        double y = TopMarginDip + Math.Max(0, (availableH - displayH) / 2);
        if (y + displayH > viewportH)
        {
            y = Math.Max(0, viewportH - displayH);
        }

        var rect = new Rect(x, y, displayW, displayH);

        // Derive the scale from the fit factor, not from one axis: by
        // construction displayW * pixelsPerDip == imagePixelWidth AND
        // displayH * pixelsPerDip == imagePixelHeight, for any aspect ratio.
        double pixelsPerDip = dpi / fit;
        return (rect, pixelsPerDip);
    }

    /// <summary>
    /// Clamps <paramref name="selection"/> to <paramref name="bounds"/> (the
    /// image rect while editing an existing image, so a crop can never include
    /// the dimmed area around the image). Returns <see cref="Rect.Empty"/>
    /// when they do not overlap.
    /// </summary>
    public static Rect ClampToBounds(Rect selection, Rect bounds)
    {
        var clamped = Rect.Intersect(selection, bounds);
        return clamped.IsEmpty || clamped.Width <= 0 || clamped.Height <= 0
            ? Rect.Empty
            : clamped;
    }
}
