// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Beautifies an exported bitmap: pads it on a background, rounds the image
/// corners, and drops a soft shadow. Applied only to final outputs
/// (confirm / copy / save, and therefore auto-save); OCR, image translate
/// and pinning keep the exact selection pixels. Screenshot history stores
/// the un-beautified original, so a reopened history image is beautified
/// normally on re-confirm — once, with the then-current settings — and
/// padding, corners and shadow never stack.
/// </summary>
public static class ExportBeautifier
{
    /// <summary>
    /// Pure layout: output size, image offset and the effective corner
    /// radius for an image of <paramref name="width"/>x<paramref name="height"/>.
    /// </summary>
    public static (int OutputWidth, int OutputHeight, int Offset, double Radius) ComputeLayout(
        int width,
        int height,
        BeautifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int padding = Math.Clamp(options.Padding, 0, 256);
        double radius = Math.Clamp(options.CornerRadius, 0, 64);
        radius = Math.Min(radius, Math.Min(width, height) / 2.0);

        // checked: an absurd edge must fail loudly here (the caller degrades
        // to the un-beautified export) instead of wrapping to a small or
        // negative RenderTargetBitmap size.
        return (
            checked(width + (padding * 2)),
            checked(height + (padding * 2)),
            padding,
            Math.Max(0, radius));
    }

    /// <summary>
    /// Whether a final export should be beautified: the feature is enabled
    /// and the options actually change something. No source exemption is
    /// needed: history stores un-beautified originals, so every source the
    /// editor opens (capture, clipboard, file, history) is beautified at
    /// most once per export.
    /// </summary>
    /// <param name="enabled">The user's beautify setting.</param>
    /// <param name="options">Options built from settings.</param>
    public static bool ShouldApply(bool enabled, BeautifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return enabled && !options.IsNoOp;
    }

    /// <summary>
    /// Builds the background brush for the configured solid color or gradient preset.
    /// Returns <c>null</c> for transparent solid background.
    /// </summary>
    public static Brush? CreateBackgroundBrush(BeautifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Brush? brush = options.BackgroundPreset switch
        {
            BeautifyBackgroundPreset.Ocean => MakeGradient("#0EA5E9", "#2563EB", "#1E1B4B"),
            BeautifyBackgroundPreset.Sunset => MakeGradient("#F97316", "#EC4899", "#8B5CF6"),
            BeautifyBackgroundPreset.Aurora => MakeGradient("#10B981", "#06B6D4", "#6366F1"),
            BeautifyBackgroundPreset.Lavender => MakeGradient("#E0E7FF", "#F3E8FF", "#FCE7F3"),
            BeautifyBackgroundPreset.Graphite => MakeGradient("#3F3F46", "#27272A", "#09090B"),
            _ => options.Background is Color solid ? new SolidColorBrush(solid) : null,
        };

        if (brush != null && brush.CanFreeze)
        {
            brush.Freeze();
        }

        return brush;
    }

    private static LinearGradientBrush MakeGradient(string startHex, string midHex, string endHex)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(startHex), 0.0));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(midHex), 0.5));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(endHex), 1.0));
        return brush;
    }

    /// <summary>
    /// Returns the beautified bitmap (frozen, so it can cross threads), or
    /// <paramref name="source"/> unchanged when the options are a no-op.
    /// The source must be frozen or owned by the calling thread; prefer
    /// <see cref="ApplyAsync"/> from the UI thread so the full-resolution
    /// render does not stall the overlay.
    /// </summary>
    public static BitmapSource Apply(BitmapSource source, BeautifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        if (options.IsNoOp)
        {
            return source;
        }

        int w = source.PixelWidth;
        int h = source.PixelHeight;
        var (outW, outH, offset, radius) = ComputeLayout(w, h, options);
        var imageRect = new Rect(offset, offset, w, h);

        var root = new ContainerVisual();

        if (CreateBackgroundBrush(options) is Brush backgroundBrush)
        {
            var bgVisual = new DrawingVisual();
            using (var dc = bgVisual.RenderOpen())
            {
                dc.DrawRectangle(backgroundBrush, null, new Rect(0, 0, outW, outH));
            }

            root.Children.Add(bgVisual);
        }

        int clampedIntensity = Math.Clamp(options.ShadowIntensity, 0, 100);
        if (options.Shadow && clampedIntensity > 0)
        {
            double blur = Math.Clamp(offset * (0.35 + (0.50 * clampedIntensity / 100.0)), 4, 56);
            double shiftY = Math.Max(2, offset / 6.0);
            byte alpha = (byte)Math.Round(clampedIntensity / 100.0 * 180.0);
            var shadowVisual = new DrawingVisual
            {
                Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian },
            };
            using (var dc = shadowVisual.RenderOpen())
            {
                var shadowRect = new Rect(imageRect.X, imageRect.Y + shiftY, w, h);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0)),
                    null,
                    shadowRect,
                    radius,
                    radius);
            }

            root.Children.Add(shadowVisual);
        }

        var imageVisual = new DrawingVisual();
        using (var dc = imageVisual.RenderOpen())
        {
            if (radius > 0)
            {
                dc.PushClip(new RectangleGeometry(imageRect, radius, radius));
            }

            dc.DrawImage(source, imageRect);
            if (radius > 0)
            {
                dc.Pop();
            }
        }

        root.Children.Add(imageVisual);

        var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);

        // Freeze before handing the bitmap to another thread: an unfrozen
        // RenderTargetBitmap is Dispatcher-affine to the thread that created
        // it, so even reading PixelWidth on the UI thread would throw when
        // Apply ran on the thread pool (see ApplyAsync).
        if (rtb.CanFreeze)
        {
            rtb.Freeze();
        }

        return rtb;
    }

    /// <summary>
    /// Beautifies on the thread pool so a full-resolution render (padding,
    /// rounded-corner clip, gaussian shadow blur) does not stall the overlay
    /// UI thread. Must be <i>called</i> on the thread that owns
    /// <paramref name="source"/>: the snapshot is taken there, the render
    /// itself runs in the background, and the frozen result can be used from
    /// any thread. Returns <paramref name="source"/> unchanged for no-op
    /// options. Same Task.Run + frozen-snapshot pattern as
    /// <see cref="PngEncoder.EncodeAsync"/> and the image-translate renderer.
    /// </summary>
    /// <param name="source">Export bitmap owned by the calling thread.</param>
    /// <param name="options">Beautification options.</param>
    /// <param name="cancellationToken">
    /// Cancels the background render before it starts; a render already in
    /// flight runs to completion.
    /// </param>
    public static Task<BitmapSource> ApplyAsync(
        BitmapSource source,
        BeautifyOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        if (options.IsNoOp)
        {
            return Task.FromResult(source);
        }

        BitmapSource frozen = FreezeSnapshot(source);
        return Task.Run(() => Apply(frozen, options), cancellationToken);
    }

    /// <summary>
    /// Returns a frozen snapshot safe to read off the calling thread without
    /// ever freezing the caller's bitmap. Materializing copies only this
    /// bitmap's own pixels; <see cref="Freezable.Clone"/> would deep-copy
    /// the whole chained source (a crop over the editor's live full-desktop
    /// bitmap) on the UI thread. Already-frozen inputs are returned as-is,
    /// which is the normal export path (selection materialized once).
    /// </summary>
    private static BitmapSource FreezeSnapshot(BitmapSource bitmap)
        => bitmap.IsFrozen ? bitmap : BitmapPreview.MaterializeFrozen(bitmap);
}
