// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Export beautification options (padding / rounded corners / shadow / background).</summary>
public sealed record BeautifyOptions
{
    /// <summary>Padding around the image in output pixels (0-256).</summary>
    public int Padding { get; init; } = 32;

    /// <summary>Corner radius of the image in output pixels (0-64, clamped to half the short edge).</summary>
    public int CornerRadius { get; init; } = 12;

    /// <summary>Draw a soft drop shadow under the image.</summary>
    public bool Shadow { get; init; } = true;

    /// <summary>Background color behind the padding; <c>null</c> = transparent.</summary>
    public Color? Background { get; init; } = Colors.White;

    /// <summary>Builds options from settings, clamping every value.</summary>
    public static BeautifyOptions FromSettings(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new BeautifyOptions
        {
            Padding = Math.Clamp(settings.BeautifyPadding, 0, 256),
            CornerRadius = Math.Clamp(settings.BeautifyCornerRadius, 0, 64),
            Shadow = settings.BeautifyShadow,
            Background = string.IsNullOrWhiteSpace(settings.BeautifyBackgroundColorHex)
                ? null
                : SnipSettings.ParseColorHexOrDefault(settings.BeautifyBackgroundColorHex, Colors.White),
        };
    }

    /// <summary>True when applying these options would change nothing.</summary>
    public bool IsNoOp => Padding <= 0 && CornerRadius <= 0 && !Shadow;
}

/// <summary>
/// Beautifies an exported bitmap: pads it on a background, rounds the image
/// corners, and drops a soft shadow. Applied only to final outputs
/// (confirm / copy / save, and therefore auto-save and screenshot history);
/// OCR, image translate and pinning keep the exact selection pixels.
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
        int padding = Math.Clamp(options.Padding, 0, 256);
        double radius = Math.Clamp(options.CornerRadius, 0, 64);
        radius = Math.Min(radius, Math.Min(width, height) / 2.0);
        return (width + (padding * 2), height + (padding * 2), padding, Math.Max(0, radius));
    }

    /// <summary>
    /// Returns the beautified bitmap, or <paramref name="source"/> unchanged
    /// when the options are a no-op. Must run on the UI thread (the source
    /// is Dispatcher-affine), like the rest of export composition.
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

        if (options.Background is Color background)
        {
            var bgVisual = new DrawingVisual();
            using (var dc = bgVisual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(background), null, new Rect(0, 0, outW, outH));
            }

            root.Children.Add(bgVisual);
        }

        if (options.Shadow)
        {
            double blur = Math.Clamp(offset * 0.6, 4, 40);
            double shiftY = Math.Max(2, offset / 6.0);
            var shadowVisual = new DrawingVisual
            {
                Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian },
            };
            using (var dc = shadowVisual.RenderOpen())
            {
                var shadowRect = new Rect(imageRect.X, imageRect.Y + shiftY, w, h);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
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
        return rtb;
    }
}
