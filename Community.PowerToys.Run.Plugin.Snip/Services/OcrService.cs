// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Text extraction / image-translate OCR, backed solely by the built-in
/// PaddleOCR engine (<see cref="SimdPaddleOcrService"/>). The former WeChat
/// and Windows OCR engines were removed; legacy
/// <see cref="SnipSettings.OcrEngine"/> values are migrated to
/// <see cref="OcrEngineKind.SimdPaddle"/> on load and ignored here.
/// </summary>
public static class OcrService
{
    /// <summary>True while a PaddleOCR recognition is already running.</summary>
    public static bool IsBusy => SimdPaddleOcrService.IsBusy;

    /// <summary>
    /// Warms PaddleOCR so the first recognition after the user finishes
    /// selecting a region does not pay the startup cost. Blocking: callers
    /// must run this on a background thread (the snip overlay does).
    /// </summary>
    public static void Prewarm(SnipSettings settings)
    {
        if (settings == null || !settings.PrewarmOcrOnCapture)
        {
            return;
        }

        if (settings.OcrBackend == OcrBackendKind.Cpu)
        {
            SimdPaddleOcrService.Prewarm(OcrBackendKind.Cpu);
            return;
        }

        // Initializing Vulkan (or Auto, which may pick a GPU) while the
        // snip overlay is being captured and first painted can blank the
        // D3D composition on some drivers. The GPU backend loads on the
        // first recognition instead, after the overlay is hidden.
        Log.Info(
            $"Snip OCR prewarm skipped for {settings.OcrBackend} backend; it loads on first recognition.",
            typeof(OcrService));
    }

    /// <summary>Recognizes lines with PaddleOCR.</summary>
    /// <remarks>
    /// Small selections are upscaled before recognition (the detector
    /// under-recognizes small text), and recognized boxes / corners are
    /// mapped back to source-pixel space either way.
    /// </remarks>
    /// <exception cref="OcrException">Recognition failed.</exception>
    public static Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(
        byte[] png,
        SnipSettings settings,
        CancellationToken cancellationToken = default)
        => RecognizeWithSimdPaddleAsync(
            png,
            settings?.OcrBackend ?? OcrBackendKind.Cpu,
            cancellationToken);

    /// <summary>
    /// Recognizes lines from an already-decoded bitmap. PaddleOCR consumes
    /// the pixels directly, so the common full-screen path skips the PNG
    /// encode + decode round trip.
    /// </summary>
    /// <exception cref="OcrException">Recognition failed.</exception>
    public static Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(
        BitmapSource image,
        SnipSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        return RecognizeWithSimdPaddleAsync(
            image,
            settings?.OcrBackend ?? OcrBackendKind.Cpu,
            cancellationToken);
    }

    /// <summary>
    /// Recognizes lines from a caller-owned BGRA32 buffer shared with the QR
    /// scanner (one frame copy for both). No upscaling: callers use this only
    /// when <see cref="OcrUpscalePolicy.NeedsUpscale"/> is false.
    /// </summary>
    public static Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(
        ReadOnlyMemory<byte> bgra,
        int width,
        int height,
        int stride,
        SnipSettings settings,
        CancellationToken cancellationToken = default)
        => SimdPaddleOcrService.RecognizeLinesAsync(
            bgra,
            width,
            height,
            stride,
            settings?.OcrBackend ?? OcrBackendKind.Cpu,
            cancellationToken);

    /// <summary>
    /// Small selections are upscaled up front (the detector does not enlarge
    /// below its side-length limit either, and a 2x upscale only ever helps),
    /// then boxes are mapped back to source space.
    /// </summary>
    private static async Task<IReadOnlyList<OcrTextLine>> RecognizeWithSimdPaddleAsync(
        byte[] png,
        OcrBackendKind backend,
        CancellationToken cancellationToken)
    {
        var size = PngReader.TryReadSize(png);
        if (size is { Width: > 0, Height: > 0 } && OcrUpscalePolicy.NeedsUpscale(size.Value.Width, size.Value.Height))
        {
            var (upscaled, scale) = await UpscalePngAsync(png, cancellationToken).ConfigureAwait(false);
            if (upscaled != null)
            {
                Log.Info(
                    $"Snip OCR: upscaled small image for recognition (scale {scale:0.##}).",
                    typeof(OcrService));
                var lines = await SimdPaddleOcrService.RecognizeLinesAsync(upscaled, backend, cancellationToken).ConfigureAwait(false);
                return MapLinesToSource(lines, scale);
            }
        }

        return await SimdPaddleOcrService.RecognizeLinesAsync(png, backend, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Bitmap counterpart of the PaddleOCR path (no PNG round trip).</summary>
    private static async Task<IReadOnlyList<OcrTextLine>> RecognizeWithSimdPaddleAsync(
        BitmapSource image,
        OcrBackendKind backend,
        CancellationToken cancellationToken)
    {
        var plan = OcrUpscalePolicy.PlanUpscale(image.PixelWidth, image.PixelHeight);
        if (plan is { Width: > 0, Height: > 0 })
        {
            var scaled = new TransformedBitmap(
                image,
                new ScaleTransform(
                    plan.Value.Width / (double)image.PixelWidth,
                    plan.Value.Height / (double)image.PixelHeight));
            scaled.Freeze();
            double scale = OcrUpscalePolicy.ActualScale(
                image.PixelWidth,
                image.PixelHeight,
                plan.Value.Width,
                plan.Value.Height);
            Log.Info(
                $"Snip OCR: upscaled small image for recognition (scale {scale:0.##}).",
                typeof(OcrService));
            var lines = await SimdPaddleOcrService.RecognizeLinesAsync(scaled, backend, cancellationToken).ConfigureAwait(false);
            return MapLinesToSource(lines, scale);
        }

        return await SimdPaddleOcrService.RecognizeLinesAsync(image, backend, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(byte[]? Png, double Scale)> UpscalePngAsync(
        byte[] png,
        CancellationToken cancellationToken)
    {
        var (upscaled, scale) = await Task.Run(
            () =>
            {
                var source = PngReader.DecodeFrozen(png);
                if (source == null)
                {
                    return ((byte[]?)null, 1.0);
                }

                var plan = OcrUpscalePolicy.PlanUpscale(source.PixelWidth, source.PixelHeight);
                if (plan == null)
                {
                    return ((byte[]?)null, 1.0);
                }

                var scaled = new TransformedBitmap(
                    source,
                    new ScaleTransform(
                        plan.Value.Width / (double)source.PixelWidth,
                        plan.Value.Height / (double)source.PixelHeight));
                scaled.Freeze();
                return (PngEncoder.Encode(scaled), OcrUpscalePolicy.ActualScale(
                    source.PixelWidth,
                    source.PixelHeight,
                    plan.Value.Width,
                    plan.Value.Height));
            },
            cancellationToken).ConfigureAwait(false);
        return (upscaled, scale);
    }

    private static IReadOnlyList<OcrTextLine> MapLinesToSource(IReadOnlyList<OcrTextLine> lines, double scale)
    {
        if (Math.Abs(scale - 1.0) < 0.0001)
        {
            return lines;
        }

        var mapped = new List<OcrTextLine>(lines.Count);
        foreach (var line in lines)
        {
            mapped.Add(new OcrTextLine(
                line.Text,
                OcrUpscalePolicy.MapBox(line.Box, scale),
                line.Confidence,
                OcrUpscalePolicy.MapCorners(line.Corners, scale),
                OcrUpscalePolicy.MapCharBoxes(line.CharBoxes, scale)));
        }

        return mapped;
    }

    /// <summary>
    /// Dedicated OCR entry for image translation: PaddleOCR with CTC
    /// character alignment and zero-copy bitmap input when available.
    /// </summary>
    public static Task<IReadOnlyList<OcrTextLine>> RecognizeForTranslateAsync(
        BitmapSource image,
        byte[]? png,
        SnipSettings settings,
        CancellationToken cancellationToken = default)
    {
        var backend = settings?.OcrBackend ?? OcrBackendKind.Cpu;
        if (image != null)
        {
            return RecognizeWithSimdPaddleAsync(image, backend, cancellationToken);
        }

        return RecognizeWithSimdPaddleAsync(png!, backend, cancellationToken);
    }
}
