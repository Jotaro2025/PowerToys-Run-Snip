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
/// original resolution even when the preview is scaled down.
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

        double dpi = windowDpiScale > 0 ? windowDpiScale : 1.0;
        double viewportW = Math.Max(1, viewportDipWidth);
        double viewportH = Math.Max(1, viewportDipHeight);

        // Natural size: one image pixel per physical screen pixel.
        double naturalW = imagePixelWidth / dpi;
        double naturalH = imagePixelHeight / dpi;

        double availableW = Math.Max(1, viewportW - (2 * SideMarginDip));
        double availableH = Math.Max(1, viewportH - TopMarginDip - BottomReserveDip);

        // Shrink to fit, never upscale past 1:1 physical pixels.
        double fit = Math.Min(1.0, Math.Min(availableW / naturalW, availableH / naturalH));
        double displayW = Math.Max(1, naturalW * fit);
        double displayH = Math.Max(1, naturalH * fit);

        double x = Math.Max(0, (viewportW - displayW) / 2);
        double y = TopMarginDip + Math.Max(0, (availableH - displayH) / 2);
        if (y + displayH > viewportH)
        {
            y = Math.Max(0, viewportH - displayH);
        }

        var rect = new Rect(x, y, displayW, displayH);
        double pixelsPerDip = imagePixelWidth / displayW;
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
